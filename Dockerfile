# syntax=docker/dockerfile:1
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Project files first, so a code change does not download every package again.
COPY global.json Directory.Build.props ./
COPY Clinix.Domain/Clinix.Domain.csproj Clinix.Domain/
COPY Clinix.Application/Clinix.Application.csproj Clinix.Application/
COPY Clinix.Infrastructure/Clinix.Infrastructure.csproj Clinix.Infrastructure/
COPY Clinix.Web/Clinix.Web.csproj Clinix.Web/
RUN dotnet restore Clinix.Web/Clinix.Web.csproj

COPY Clinix.Domain/ Clinix.Domain/
COPY Clinix.Application/ Clinix.Application/
COPY Clinix.Infrastructure/ Clinix.Infrastructure/
COPY Clinix.Web/ Clinix.Web/
RUN dotnet publish Clinix.Web/Clinix.Web.csproj -c Release -o /app --no-restore -p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app ./

ENV ASPNETCORE_HTTP_PORTS=8080 \
    Logging__Console__FormatterName=json \
    DOTNET_EnableDiagnostics=0
EXPOSE 8080
USER $APP_UID

# The image has no curl, so the probe speaks HTTP through bash.
HEALTHCHECK --interval=15s --timeout=5s --start-period=60s --retries=4 \
    CMD ["bash", "-c", "exec 3<>/dev/tcp/127.0.0.1/8080 && printf 'GET /health/ready HTTP/1.0\\r\\nHost: localhost\\r\\n\\r\\n' >&3 && head -1 <&3 | grep -q ' 200 '"]

ENTRYPOINT ["dotnet", "Clinix.Web.dll"]
