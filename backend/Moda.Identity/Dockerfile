FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY backend/Moda.Identity/Moda.Identity.csproj backend/Moda.Identity/
COPY backend/Infrastructure/ServiceSecrets.cs backend/Infrastructure/
COPY backend/Infrastructure/ContractOpenApi.cs backend/Infrastructure/
COPY backend/Infrastructure/DatabaseReadinessCheck.cs backend/Infrastructure/
COPY backend/Infrastructure/Observability.cs backend/Infrastructure/
RUN dotnet restore backend/Moda.Identity/Moda.Identity.csproj
COPY backend/Moda.Identity/ backend/Moda.Identity/
RUN dotnet publish backend/Moda.Identity/Moda.Identity.csproj --no-restore -c Release -o /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out .
RUN mkdir -p /app/keys && chown $APP_UID /app/keys
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Moda.Identity.dll"]
