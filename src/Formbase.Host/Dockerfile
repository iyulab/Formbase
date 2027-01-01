# syntax=docker/dockerfile:1
# Build context is the repository root: the host is one project among several, and restore needs the
# solution-wide props before it can resolve any of them.
ARG DOTNET_RUNTIME=mcr.microsoft.com/dotnet/aspnet:11.0

FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src

# README.md travels with them: Directory.Build.props includes the repo-root readme as a packaging
# item for every project in the tree, so its absence is a missing item rather than a skipped one.
COPY Directory.Build.props Directory.Packages.props nuget.config README.md ./

# Project files first, so a source-only change does not invalidate the restore layer.
COPY src/Formbase.Core/Formbase.Core.csproj src/Formbase.Core/
COPY src/Formbase.DependencyInjection/Formbase.DependencyInjection.csproj src/Formbase.DependencyInjection/
COPY src/Formbase.Mcp/Formbase.Mcp.csproj src/Formbase.Mcp/
COPY src/Formbase.MorphDb/Formbase.MorphDb.csproj src/Formbase.MorphDb/
COPY src/Formbase.Postgres/Formbase.Postgres.csproj src/Formbase.Postgres/
COPY src/Formbase.SchemaIntelligence/Formbase.SchemaIntelligence.csproj src/Formbase.SchemaIntelligence/
COPY src/Formbase.Host/Formbase.Host.csproj src/Formbase.Host/

RUN dotnet restore src/Formbase.Host/Formbase.Host.csproj

COPY src/ src/

# Publish stage
FROM build AS publish
RUN dotnet publish src/Formbase.Host/Formbase.Host.csproj -c Release -o /app/publish /p:UseAppHost=false

FROM ${DOTNET_RUNTIME} AS base

# What the image has to say about the parts it is made of, read from those parts (/licenses in the image).
FROM publish AS notices
ARG DOTNET_RUNTIME
ADD https://github.com/iyulab/dotnet-ci-actions.git#e776816570f8a0ced0e0be00b73e1cab23c223e3:image-notices /notices
COPY --from=base /var/lib/dpkg/status /base/status
COPY --from=base /usr/share/doc /base/doc
RUN dotnet run --file /notices/notices.cs Formbase /app/publish/Formbase.Host.deps.json /licenses "$DOTNET_RUNTIME" /base
COPY LICENSE /licenses/

# Runtime stage
FROM base AS final
WORKDIR /app

# The base image names itself in these labels, and an image that does not say otherwise is called "ubuntu".
LABEL org.opencontainers.image.title="Formbase" \
      org.opencontainers.image.description="A raw-first document engine: stores documents before their schema is designed and projects typed tables from them once it is declared" \
      org.opencontainers.image.licenses="Apache-2.0"

COPY --from=publish /app/publish .
COPY --from=notices /licenses /licenses

# Switch to built-in non-root user
USER $APP_UID

EXPOSE 8080

# The image has neither curl nor wget, so the healthcheck asks the host with the host: the same
# binary, invoked with a flag, reads /health/ready over the loopback port and exits 0 or 1. A
# healthcheck that assumed a package the base image does not carry would report unhealthy for a
# reason that has nothing to do with the service.
HEALTHCHECK --interval=10s --timeout=5s --retries=12 --start-period=20s     CMD ["dotnet", "Formbase.Host.dll", "--health-check"]

# The port by the setting the base image already uses (ASPNETCORE_HTTP_PORTS), which is also what the
# healthcheck above reads. Setting ASPNETCORE_URLS beside it makes the host warn on every start that it is
# overriding the first with the second.
ENV ASPNETCORE_HTTP_PORTS=8080
# The runtime image carries no GSSAPI library, so the Npgsql driver can never negotiate GSS encryption here; with the
# durable profile it used to find that out on every start and print `Cannot load library libgssapi_krb5.so.2`. Saying so
# once is the same behaviour without the noise. Override it (or the connection string's `Gss Encryption Mode`) in an image
# that adds the library.
ENV PGGSSENCMODE=disable
ENV ASPNETCORE_ENVIRONMENT=Production

ENTRYPOINT ["dotnet", "Formbase.Host.dll"]
