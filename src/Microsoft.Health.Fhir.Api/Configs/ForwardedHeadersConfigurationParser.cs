// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Linq;
using System.Net;
using Microsoft.AspNetCore.Http;

namespace Microsoft.Health.Fhir.Api.Configs
{
    /// <summary>
    /// Parses <see cref="ForwardedHeadersConfiguration"/> entries.
    /// Invalid entries throw <see cref="InvalidOperationException"/> so startup fails
    /// instead of trusting a malformed value.
    /// </summary>
    public static class ForwardedHeadersConfigurationParser
    {
        /// <summary>
        /// Parses a trusted proxy IP address.
        /// </summary>
        /// <param name="value">The configured proxy entry.</param>
        /// <returns>The parsed address.</returns>
        /// <exception cref="InvalidOperationException">The entry is not an IP address.</exception>
        public static IPAddress ParseProxy(string value)
        {
            if (!IPAddress.TryParse(value, out IPAddress address))
            {
                throw new InvalidOperationException($"Invalid FhirServer:ForwardedHeaders:KnownProxies entry '{value}'. Expected an IP address.");
            }

            return address;
        }

        /// <summary>
        /// Parses a trusted proxy network in CIDR notation.
        /// </summary>
        /// <param name="value">The configured network entry, for example <c>10.0.0.0/8</c>.</param>
        /// <returns>The parsed network.</returns>
        /// <exception cref="InvalidOperationException">The entry is not valid CIDR notation.</exception>
        public static IPNetwork ParseNetwork(string value)
        {
            if (!IPNetwork.TryParse(value, out IPNetwork network))
            {
                throw new InvalidOperationException($"Invalid FhirServer:ForwardedHeaders:KnownNetworks entry '{value}'. Expected CIDR notation, e.g. 10.0.0.0/8.");
            }

            return network;
        }

        /// <summary>
        /// Parses an allowed forwarded host. <c>*</c> and a leading <c>*.</c> are accepted.
        /// A bare IPv6 address is returned in brackets.
        /// </summary>
        /// <param name="value">The configured host entry.</param>
        /// <returns>The host name, without a port.</returns>
        /// <exception cref="InvalidOperationException">The entry is blank, includes a port, or includes a scheme or path.</exception>
        public static string ParseAllowedHost(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new InvalidOperationException("Invalid FhirServer:ForwardedHeaders:AllowedHosts entry. Entries must not be blank.");
            }

            string trimmed = value.Trim();

            // A host name never contains '/', so this rejects both a path and a scheme (https://...).
            // It runs before the port check, which would otherwise misreport 'https://host' as a port.
            if (trimmed.Contains('/', StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Invalid FhirServer:ForwardedHeaders:AllowedHosts entry '{value}'. Entries must not include a scheme or path. Specify only the host name.");
            }

            string hostName;
            HostString parsedHost;
            try
            {
                parsedHost = new HostString(trimmed);
                hostName = parsedHost.Host;
            }
            catch (ArgumentException ex)
            {
                throw new InvalidOperationException(
                    $"Invalid FhirServer:ForwardedHeaders:AllowedHosts entry '{value}'. Expected a valid host name.",
                    ex);
            }

            if (string.IsNullOrWhiteSpace(hostName))
            {
                throw new InvalidOperationException($"Invalid FhirServer:ForwardedHeaders:AllowedHosts entry '{value}'. Expected a host name.");
            }

            if (HasPortDelimiter(parsedHost, trimmed))
            {
                throw new InvalidOperationException(
                    $"Invalid FhirServer:ForwardedHeaders:AllowedHosts entry '{value}'. Entries must not include a port. Specify only the host name.");
            }

            // ForwardedHeadersOptions.AllowedHosts expects entries without ports.
            return hostName;
        }

        // HostString.Port is null for non-numeric or empty ports, so detect the delimiter as well.
        private static bool HasPortDelimiter(HostString host, string value)
        {
            if (host.Port.HasValue)
            {
                return true;
            }

            int closingBracket = value.IndexOf(']', StringComparison.Ordinal);
            if (closingBracket >= 0)
            {
                return closingBracket < value.Length - 1;
            }

            // Two or more colons without brackets is a bare IPv6 address, not a port.
            return value.Count(c => c == ':') == 1;
        }
    }
}
