# Runtime image for the elastic transaction spike. The build context is the staging directory that
# infra/scripts/Build-SpikeImage.ps1 creates: portable `dotnet publish` outputs of the spike (app/) and
# of the SchemaManager console (schemamanager/). Building from a staged publish keeps the context small,
# and the root .dockerignore, which excludes tools/, does not apply.
#
# Same runtime base as build/docker/Dockerfile. The -extra variant includes ICU, which SqlClient needs
# (it does not support globalization-invariant mode).
FROM mcr.microsoft.com/dotnet/aspnet:11.0.0-azurelinux4.0-distroless-extra@sha256:22c39cca278856250041b47eeb5a4e4049c78c98ea7d97803c235ef5e9259a65

ENV DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false \
    DOTNET_CLI_TELEMETRY_OPTOUT=1

WORKDIR /app
COPY app/ /app/
COPY schemamanager/ /app/schemamanager/

USER app

# The crash-child scenarios re-launch this process through Environment.ProcessPath (dotnet) and the
# entry assembly, so the ENTRYPOINT must stay "dotnet <dll>".
ENTRYPOINT ["dotnet", "/app/Microsoft.Health.Internal.Fhir.ElasticTransactionSpike.dll"]
