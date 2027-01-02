// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Buffers;
using System.IO;
using System.Linq;
using System.Text;
using EnsureThat;
using Hl7.Fhir.Model;
using Hl7.Fhir.Serialization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Formatters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.Razor;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewEngines;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Health.Fhir.Api.Models;
using Microsoft.Health.Fhir.Core.Extensions;
using Microsoft.Health.Fhir.Core.Features.Persistence;
using Microsoft.Health.Fhir.Core.Features.Validation.Narratives;
using Microsoft.Health.Fhir.Shared.Core.Features.Search;
using Newtonsoft.Json;
using Task = System.Threading.Tasks.Task;

namespace Microsoft.Health.Fhir.Api.Features.Formatters
{
    public class HtmlOutputFormatter : TextOutputFormatter
    {
        private readonly FhirJsonSerializer _fhirJsonSerializer;
        private readonly ResourceDeserializer _deserializer;
        private readonly ILogger<HtmlOutputFormatter> _logger;
        private readonly INarrativeHtmlSanitizer _htmlSanitizer;
        private IArrayPool<char> _charPool;

        public HtmlOutputFormatter(
            FhirJsonSerializer fhirJsonSerializer,
            ResourceDeserializer deserializer,
            ILogger<HtmlOutputFormatter> logger,
            INarrativeHtmlSanitizer htmlSanitizer,
            ArrayPool<char> charPool)
        {
            EnsureArg.IsNotNull(fhirJsonSerializer, nameof(fhirJsonSerializer));
            EnsureArg.IsNotNull(deserializer, nameof(deserializer));
            EnsureArg.IsNotNull(logger, nameof(logger));
            EnsureArg.IsNotNull(htmlSanitizer, nameof(htmlSanitizer));
            EnsureArg.IsNotNull(charPool, nameof(charPool));

            _fhirJsonSerializer = fhirJsonSerializer;
            _deserializer = deserializer;
            _logger = logger;
            _htmlSanitizer = htmlSanitizer;
            _charPool = new JsonArrayPool(charPool);

            SupportedEncodings.Add(Encoding.UTF8);
            SupportedMediaTypes.Add("text/html");
            SupportedMediaTypes.Add("application/xhtml+xml");
        }

        protected override bool CanWriteType(Type type)
        {
            EnsureArg.IsNotNull(type, nameof(type));

            return typeof(Resource).IsAssignableFrom(type);
        }

        public override async Task WriteResponseBodyAsync(OutputFormatterWriteContext context, Encoding selectedEncoding)
        {
            EnsureArg.IsNotNull(context, nameof(context));
            EnsureArg.IsNotNull(selectedEncoding, nameof(selectedEncoding));

            IRazorViewEngine engine = context.HttpContext.RequestServices.GetService<IRazorViewEngine>();
            ITempDataProvider tempDataProvider = context.HttpContext.RequestServices.GetService<ITempDataProvider>();

            context.HttpContext.AllowSynchronousIO();

            var actionContext = new ActionContext(context.HttpContext, context.HttpContext.GetRouteData(), new ActionDescriptor());

            await using TextWriter textWriter = context.WriterFactory(context.HttpContext.Response.Body, selectedEncoding);
            var viewName = "ViewJson";
            ViewEngineResult viewResult = engine.FindView(actionContext, viewName, true);

            if (viewResult.View == null)
            {
                throw new FileNotFoundException(Api.Resources.ViewNotFound, $"{viewName}.cshtml");
            }

            var resourceInstance = (Resource)context.Object;
            string div = null;

            if (resourceInstance is Hl7.Fhir.Model.Bundle bundle)
            {
                foreach (RawBundleEntryComponent rawEntry in bundle.Entry.OfType<RawBundleEntryComponent>().Where(x => x.Resource == null && x.ResourceElement != null))
                {
                    rawEntry.Resource = rawEntry.ResourceElement.ToPoco<Resource>(_deserializer);
                }
            }

            if (resourceInstance is DomainResource domainResourceInstance && !string.IsNullOrEmpty(domainResourceInstance.Text?.Div))
            {
                div = _htmlSanitizer.Sanitize(domainResourceInstance.Text.Div);
            }

            var stringBuilder = new StringBuilder();
            await using (var stringWriter = new StringWriter(stringBuilder))
            await using (var jsonTextWriter = new JsonTextWriter(stringWriter))
            {
                jsonTextWriter.ArrayPool = _charPool;
                jsonTextWriter.Formatting = Formatting.Indented;

                await _fhirJsonSerializer.SerializeAsync(
                    resourceInstance,
                    jsonTextWriter,
                    context.HttpContext.GetSummaryTypeOrDefault(),
                    context.HttpContext.GetElementsOrDefault().ToArray());
            }

            var viewDictionary = new ViewDataDictionary(new EmptyModelMetadataProvider(), new ModelStateDictionary())
            {
                Model = new CodePreviewModel
                {
                    Code = stringBuilder.ToString(),
                    Div = div,
                },
            };

            var viewContext = new ViewContext(
                actionContext,
                viewResult.View,
                viewDictionary,
                new TempDataDictionary(actionContext.HttpContext, tempDataProvider),
                textWriter,
                new HtmlHelperOptions());

            await viewResult.View.RenderAsync(viewContext);
        }
    }
}
