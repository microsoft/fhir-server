// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Health.Fhir.Tests.Common;
using Microsoft.Health.Test.Utilities;
using Xunit;

namespace Microsoft.Health.Fhir.Api.UnitTests.Registration
{
    [Trait(Traits.OwningTeam, OwningTeam.Fhir)]
    [Trait(Traits.Category, Categories.Security)]
    public class ForwardedHeadersConfigurationTests
    {
        private const string AppliedResult = "forwarded.example|/injected";
        private const string IgnoredResult = "localhost|";

        [Fact]
        public void GivenForwardedHeadersEnabledWithoutTrustedForwarders_WhenResolvingOptions_ThenTrustRestrictionIsCleared()
        {
            using ServiceProvider provider = BuildProvider(new Dictionary<string, string>
            {
                ["ASPNETCORE_FORWARDEDHEADERS_ENABLED"] = "true",
            });

            ForwardedHeadersOptions options = provider.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;

            Assert.Empty(options.KnownProxies);
            Assert.Empty(options.KnownIPNetworks);
            Assert.Empty(options.AllowedHosts);
        }

        [Fact]
        public void GivenMultipleAllowedHostsConfigured_WhenResolvingOptions_ThenAllAreLoadedTrimmed()
        {
            using ServiceProvider provider = BuildProvider(new Dictionary<string, string>
            {
                ["ASPNETCORE_FORWARDEDHEADERS_ENABLED"] = "true",
                ["FhirServer:ForwardedHeaders:AllowedHosts:0"] = "myservice.example.com",
                ["FhirServer:ForwardedHeaders:AllowedHosts:1"] = " *.example.org ",
            });

            ForwardedHeadersOptions options = provider.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;

            Assert.Equal(new[] { "myservice.example.com", "*.example.org" }, options.AllowedHosts);
        }

        [Theory]
        [InlineData("10.0.0.4", "forwarded.example", "forwarded.example|/injected")]
        [InlineData("10.0.0.4", "other.example", "localhost|/injected")]
        [InlineData("198.51.100.7", "forwarded.example", "localhost|")]
        [InlineData("198.51.100.7", "other.example", "localhost|")]
        public async Task GivenProxiesAndAllowedHostsConfigured_WhenRequestHasForwardedHost_ThenHostIsAppliedOnlyWhenCallerIsTrustedAndHostIsAllowed(
            string callerAddress,
            string allowedHost,
            string expectedResult)
        {
            string body = await SendForwardedRequestAsync(
                new Dictionary<string, string>
                {
                    ["FhirServer:ForwardedHeaders:KnownProxies:0"] = "10.0.0.4",
                    ["FhirServer:ForwardedHeaders:AllowedHosts:0"] = allowedHost,
                },
                callerAddress);

            Assert.Equal(expectedResult, body);
        }

        [Fact]
        public void GivenOnlyTrustedProxiesConfigured_WhenResolvingOptions_ThenOnlyConfiguredProxiesAreTrusted()
        {
            using ServiceProvider provider = BuildProvider(new Dictionary<string, string>
            {
                ["ASPNETCORE_FORWARDEDHEADERS_ENABLED"] = "true",
                ["FhirServer:ForwardedHeaders:KnownProxies:0"] = "10.0.0.4",
            });

            ForwardedHeadersOptions options = provider.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;

            Assert.Equal(new[] { IPAddress.Parse("10.0.0.4") }, options.KnownProxies);
            Assert.Empty(options.KnownIPNetworks);
        }

        [Fact]
        public void GivenOnlyTrustedNetworksConfigured_WhenResolvingOptions_ThenProxiesAreClearedAndNetworksAdded()
        {
            using ServiceProvider provider = BuildProvider(new Dictionary<string, string>
            {
                ["ASPNETCORE_FORWARDEDHEADERS_ENABLED"] = "true",
                ["FhirServer:ForwardedHeaders:KnownNetworks:0"] = "10.244.0.0/16",
            });

            ForwardedHeadersOptions options = provider.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;

            Assert.Empty(options.KnownProxies);
            Assert.Single(options.KnownIPNetworks, n => n.BaseAddress.Equals(IPAddress.Parse("10.244.0.0")) && n.PrefixLength == 16);
        }

        [Theory]
        [InlineData("FhirServer:ForwardedHeaders:KnownProxies:0", "not-an-ip")]
        [InlineData("FhirServer:ForwardedHeaders:KnownNetworks:0", "10.0.0.0")]
        [InlineData("FhirServer:ForwardedHeaders:KnownNetworks:0", "10.0.0.0/33")]
        [InlineData("FhirServer:ForwardedHeaders:KnownNetworks:0", "bad/8")]
        public void GivenInvalidTrustedForwarder_WhenBuildingTheServerGraph_ThenStartupFails(string key, string value)
        {
            Assert.Throws<InvalidOperationException>(() => BuildProvider(new Dictionary<string, string>
            {
                ["ASPNETCORE_FORWARDEDHEADERS_ENABLED"] = "true",
                [key] = value,
            }));
        }

        [Fact]
        public void GivenOnlyAllowedHostsConfigured_WhenResolvingOptions_ThenOnlyConfiguredHostsAreAllowed()
        {
            using ServiceProvider provider = BuildProvider(new Dictionary<string, string>
            {
                ["ASPNETCORE_FORWARDEDHEADERS_ENABLED"] = "true",
                ["FhirServer:ForwardedHeaders:AllowedHosts:0"] = "forwarded.example",
            });

            ForwardedHeadersOptions options = provider.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;

            Assert.Equal(new[] { "forwarded.example" }, options.AllowedHosts);
            Assert.Empty(options.KnownProxies);
            Assert.Empty(options.KnownIPNetworks);
        }

        [Theory]
        [InlineData("forwarded.example", "forwarded.example|/injected")]
        [InlineData("*.example", "forwarded.example|/injected")]
        [InlineData("other.example", "localhost|/injected")]
        [InlineData("example", "localhost|/injected")]
        public async Task GivenAllowedHostsConfigured_WhenRequestHasForwardedHost_ThenHostIsAppliedOnlyWhenAllowed(
            string allowedHost,
            string expectedResult)
        {
            string body = await SendForwardedRequestAsync(
                new Dictionary<string, string> { ["FhirServer:ForwardedHeaders:AllowedHosts:0"] = allowedHost },
                "10.0.0.4");

            Assert.Equal(expectedResult, body);
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData(null)]
        public void GivenBlankAllowedHost_WhenBuildingTheServerGraph_ThenStartupFails(string value)
        {
            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => BuildProvider(new Dictionary<string, string>
            {
                ["ASPNETCORE_FORWARDEDHEADERS_ENABLED"] = "true",
                ["FhirServer:ForwardedHeaders:AllowedHosts:0"] = value,
            }));
            Assert.Contains("AllowedHosts", ex.Message);
        }

        [Theory]
        [InlineData("example.com:443", "must not include a port")]
        [InlineData("*.example.com:8080", "must not include a port")]
        [InlineData("[::1]:443", "must not include a port")]
        [InlineData("localhost:5000", "must not include a port")]
        [InlineData("example.com:https", "must not include a port")]
        [InlineData("example.com:", "must not include a port")]
        [InlineData("*.example.com:443x", "must not include a port")]
        [InlineData("[::1]:x", "must not include a port")]
        [InlineData("example.com/path", "must not include a scheme or path")]
        [InlineData("example.com/", "must not include a scheme or path")]
        [InlineData("https://example.com", "must not include a scheme or path")]
        [InlineData("https://example.com:443", "must not include a scheme or path")]
        [InlineData("//example.com", "must not include a scheme or path")]
        [InlineData("/", "must not include a scheme or path")]
        [InlineData(":8080", "Expected a host name")]
        public void GivenInvalidAllowedHost_WhenBuildingTheServerGraph_ThenStartupFails(string value, string expectedError)
        {
            InvalidOperationException ex = Assert.Throws<InvalidOperationException>(() => BuildProvider(new Dictionary<string, string>
            {
                ["ASPNETCORE_FORWARDEDHEADERS_ENABLED"] = "true",
                ["FhirServer:ForwardedHeaders:AllowedHosts:0"] = value,
            }));
            Assert.Contains("AllowedHosts", ex.Message);
            Assert.Contains(expectedError, ex.Message);
        }

        [Theory]
        [InlineData("example.com", "example.com")]
        [InlineData("  example.com  ", "example.com")]
        [InlineData("*.example.com", "*.example.com")]
        [InlineData("*", "*")]
        [InlineData("[::1]", "[::1]")]
        [InlineData("::1", "[::1]")]
        [InlineData("10.0.0.4", "10.0.0.4")]
        public void GivenValidAllowedHost_WhenResolvingOptions_ThenHostIsLoadedWithoutPort(string value, string expected)
        {
            using ServiceProvider provider = BuildProvider(new Dictionary<string, string>
            {
                ["ASPNETCORE_FORWARDEDHEADERS_ENABLED"] = "true",
                ["FhirServer:ForwardedHeaders:AllowedHosts:0"] = value,
            });

            ForwardedHeadersOptions options = provider.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;

            Assert.Equal(new[] { expected }, options.AllowedHosts);
        }

        [Theory]
        [InlineData("FhirServer:ForwardedHeaders:KnownProxies:0", "10.0.0.4", "10.0.0.4", true)]
        [InlineData("FhirServer:ForwardedHeaders:KnownProxies:0", "10.0.0.4", "10.0.0.5", false)]
        [InlineData("FhirServer:ForwardedHeaders:KnownNetworks:0", "10.244.0.0/16", "10.244.1.7", true)]
        [InlineData("FhirServer:ForwardedHeaders:KnownNetworks:0", "10.244.0.0/16", "198.51.100.7", false)]
        public async Task GivenTrustedForwarderConfigured_WhenRequestHasForwardedHeaders_ThenHeadersAreAppliedOnlyForTrustedCallers(
            string key,
            string configuredValue,
            string callerAddress,
            bool expectedApplied)
        {
            string body = await SendForwardedRequestAsync(
                new Dictionary<string, string> { [key] = configuredValue },
                callerAddress);

            Assert.Equal(expectedApplied ? AppliedResult : IgnoredResult, body);
        }

        [Theory]
        [InlineData("10.0.0.4", true)]
        [InlineData("10.244.1.7", true)]
        [InlineData("198.51.100.7", false)]
        public async Task GivenProxiesAndNetworksConfigured_WhenRequestHasForwardedHeaders_ThenHeadersAreAppliedForCallersMatchingEitherList(
            string callerAddress,
            bool expectedApplied)
        {
            string body = await SendForwardedRequestAsync(
                new Dictionary<string, string>
                {
                    ["FhirServer:ForwardedHeaders:KnownProxies:0"] = "10.0.0.4",
                    ["FhirServer:ForwardedHeaders:KnownNetworks:0"] = "10.244.0.0/16",
                },
                callerAddress);

            Assert.Equal(expectedApplied ? AppliedResult : IgnoredResult, body);
        }

        [Theory]
        [InlineData("10.0.0.4", true)]
        [InlineData("10.0.0.5", true)]
        [InlineData("10.244.1.7", true)]
        [InlineData("10.245.1.7", true)]
        [InlineData("198.51.100.7", false)]
        public async Task GivenMultipleProxiesAndNetworksConfigured_WhenRequestHasForwardedHeaders_ThenEveryEntryIsTrusted(
            string callerAddress,
            bool expectedApplied)
        {
            string body = await SendForwardedRequestAsync(
                new Dictionary<string, string>
                {
                    ["FhirServer:ForwardedHeaders:KnownProxies:0"] = "10.0.0.4",
                    ["FhirServer:ForwardedHeaders:KnownProxies:1"] = "10.0.0.5",
                    ["FhirServer:ForwardedHeaders:KnownNetworks:0"] = "10.244.0.0/16",
                    ["FhirServer:ForwardedHeaders:KnownNetworks:1"] = "10.245.0.0/16",
                },
                callerAddress);

            Assert.Equal(expectedApplied ? AppliedResult : IgnoredResult, body);
        }

        private static async Task<string> SendForwardedRequestAsync(Dictionary<string, string> trustedForwarderSettings, string callerAddress)
        {
            var values = new Dictionary<string, string>(trustedForwarderSettings)
            {
                ["ASPNETCORE_FORWARDEDHEADERS_ENABLED"] = "true",
            };

            using ServiceProvider provider = BuildProvider(values);
            ForwardedHeadersOptions options = provider.GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;

            using IHost host = await new HostBuilder()
                .ConfigureWebHost(webHost => webHost
                    .UseTestServer()
                    .Configure(app =>
                    {
                        // The in-memory TestServer has no remote address, so simulate the caller.
                        app.Use((context, next) =>
                        {
                            context.Connection.RemoteIpAddress = IPAddress.Parse(callerAddress);
                            return next();
                        });
                        app.UseForwardedHeaders(options);
                        app.Run(context => context.Response.WriteAsync($"{context.Request.Host}|{context.Request.PathBase}"));
                    }))
                .StartAsync();

            using HttpClient client = host.GetTestClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, "/");
            request.Headers.Add("X-Forwarded-Host", "forwarded.example");
            request.Headers.Add("X-Forwarded-Prefix", "/injected");

            using HttpResponseMessage response = await client.SendAsync(request);
            return await response.Content.ReadAsStringAsync();
        }

        private static ServiceProvider BuildProvider(Dictionary<string, string> values)
        {
            IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
            var services = new ServiceCollection();
            services.AddFhirServer(configuration);
            return services.BuildServiceProvider();
        }
    }
}
