# syntax=docker/dockerfile:1
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props NuGet.Config ./
COPY CShells.Host/*.cs CShells.Host/*.csproj CShells.Host/packages.lock.json CShells.Host/
RUN dotnet restore CShells.Host --locked-mode \
    && dotnet publish CShells.Host --no-restore -c Release -o /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
LABEL io.valenceworks.image-profile.contract="2" \
      io.valenceworks.image-profile.provided="CShells.Abstractions,CShells.AspNetCore.Abstractions" \
      io.valenceworks.image-profile.deps="/app/CShells.Host.deps.json" \
      io.valenceworks.image-profile.tfm="net10.0" \
      org.opencontainers.image.source="https://github.com/valence-works/cshells"
COPY --from=build /out/ .
RUN mkdir -p /app/profile /app/.nuplane && chown "$APP_UID" /app/.nuplane
USER $APP_UID
EXPOSE 8080
HEALTHCHECK --interval=2s --timeout=4s --start-period=10s --retries=5 CMD ["dotnet", "/app/CShells.Host.dll", "--health-probe"]
ENTRYPOINT ["dotnet", "/app/CShells.Host.dll"]
