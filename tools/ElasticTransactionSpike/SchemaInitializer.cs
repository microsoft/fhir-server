// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Diagnostics;

namespace Microsoft.Health.Internal.Fhir.ElasticTransactionSpike;

/// <summary>Applies the latest FHIR SQL schema to every target by running the repo's SchemaManager console.</summary>
internal static class SchemaInitializer
{
    public static async Task RunAsync(SpikeOptions options, SqlConnectionFactory factory, SpikeReport report, CancellationToken cancellationToken)
    {
        if (!File.Exists(options.SchemaManagerPath))
        {
            throw new FileNotFoundException($"SchemaManager not found at '{options.SchemaManagerPath}' (use --schema-manager).", options.SchemaManagerPath);
        }

        string host = string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase) ? Environment.ProcessPath : "dotnet";
        foreach (SqlTarget target in factory.Targets)
        {
            var start = new ProcessStartInfo { FileName = host, UseShellExecute = false };
            start.ArgumentList.Add(options.SchemaManagerPath);
            start.ArgumentList.Add("apply");
            start.ArgumentList.Add("--connection-string");
            start.ArgumentList.Add(factory.BuildToolConnectionString(target));
            start.ArgumentList.Add("--latest");
            if (options.Auth == AuthMode.Entra)
            {
                start.ArgumentList.Add("--authentication-type");
                start.ArgumentList.Add("ManagedIdentity");
                if (!string.IsNullOrEmpty(options.ManagedIdentityClientId))
                {
                    start.ArgumentList.Add("--managed-identity-client-id");
                    start.ArgumentList.Add(options.ManagedIdentityClientId);
                }
            }

            SpikeLog.Info($"init-schema: applying latest FHIR schema to {target.Name}");
            var sw = Stopwatch.StartNew();
            using Process process = Process.Start(start);
            await process.WaitForExitAsync(cancellationToken);
            string line = $"init-schema {target.Name}: exit={process.ExitCode} in {sw.Elapsed.TotalSeconds:F0}s";
            SpikeLog.Info(line);
            report.Notes.Add(line);
            if (process.ExitCode != 0)
            {
                report.Error = $"SchemaManager failed for {target.Name} (exit {process.ExitCode}).";
                return;
            }
        }
    }
}
