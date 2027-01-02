FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
# restore first so the package layer is cached across source edits
COPY Directory.Build.props Switchboard.slnx ./
COPY src/Switchboard.Core/*.csproj src/Switchboard.Core/
COPY src/Switchboard.Storage.Sqlite/*.csproj src/Switchboard.Storage.Sqlite/
COPY src/Switchboard.Server/*.csproj src/Switchboard.Server/
RUN dotnet restore src/Switchboard.Server/Switchboard.Server.csproj
COPY src/ src/
RUN dotnet publish src/Switchboard.Server -c Release -o /app --no-restore /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0
LABEL org.opencontainers.image.source="https://github.com/ozcanblkn/Switchboard" \
      org.opencontainers.image.description="Switchboard: an open-source HL7 v2 integration engine" \
      org.opencontainers.image.licenses="MIT"
WORKDIR /app
# OpenLDAP client library for LDAP sign-in (System.DirectoryServices.Protocols loads libldap.so.2)
RUN apt-get update && apt-get install -y --no-install-recommends libldap2 && rm -rf /var/lib/apt/lists/*
COPY --from=build /app .
# /config: channels, templates and lookups (mount your git checkout here)
# /data:   message store and the generated first admin password
ENV ASPNETCORE_URLS=http://+:8080 \
    Switchboard__ConfigDirectory=/config \
    Switchboard__DataDirectory=/data
RUN mkdir -p /config /data /app/out && chown "$APP_UID" /config /data /app/out
VOLUME ["/data"]
# 8080 console, API and /in/ sources. MLLP, DICOM and HTTP sources with a port of their own listen on
# whatever their channels say; publish those ports too (docker run -p, or ports: in compose).
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "Switchboard.Server.dll"]
