// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.IO;
using System.Text;
using EnsureThat;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Health.Fhir.Core.Features.Security;
using Newtonsoft.Json.Linq;
using NSubstitute;

namespace Microsoft.Health.Fhir.Tests.Common
{
    /// <summary>
    /// Creates a <see cref="RoleCache"/> that reads roles.json from the given content instead of the content root.
    /// </summary>
    public static class TestRoleCache
    {
        /// <summary>
        /// Creates a cache whose roles.json is the given object serialized to JSON.
        /// </summary>
        /// <param name="roles">An object shaped like roles.json, e.g. <c>new { roles = new[] { ... } }</c>.</param>
        /// <returns>The cache.</returns>
        public static RoleCache FromJson(object roles) =>
            FromBytes(Encoding.UTF8.GetBytes(JObject.FromObject(EnsureArg.IsNotNull(roles, nameof(roles))).ToString()));

        /// <summary>
        /// Creates a cache whose roles.json is the content of the given stream. The caller still owns the stream.
        /// </summary>
        /// <param name="rolesJson">The roles.json content.</param>
        /// <returns>The cache.</returns>
        public static RoleCache FromStream(Stream rolesJson)
        {
            EnsureArg.IsNotNull(rolesJson, nameof(rolesJson));

            using var content = new MemoryStream();
            rolesJson.CopyTo(content);
            return FromBytes(content.ToArray());
        }

        // Each read of roles.json gets its own stream, which the reader (RoleCache) disposes.
        private static RoleCache FromBytes(byte[] content)
        {
            var hostEnvironment = Substitute.For<IHostEnvironment>();
            hostEnvironment.ContentRootFileProvider
                .GetFileInfo("roles.json")
                .CreateReadStream()
                .Returns(_ => new MemoryStream(content, writable: false));

            return new RoleCache(hostEnvironment, NullLogger<RoleCache>.Instance);
        }
    }
}
