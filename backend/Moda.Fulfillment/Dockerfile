FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY backend/Moda.Fulfillment/Moda.Fulfillment.csproj backend/Moda.Fulfillment/
COPY backend/Infrastructure/ServiceSecrets.cs backend/Infrastructure/
COPY backend/Infrastructure/ContractOpenApi.cs backend/Infrastructure/
COPY backend/Infrastructure/DatabaseReadinessCheck.cs backend/Infrastructure/
COPY backend/Infrastructure/Observability.cs backend/Infrastructure/
RUN dotnet restore backend/Moda.Fulfillment/Moda.Fulfillment.csproj
COPY backend/Moda.Fulfillment/ backend/Moda.Fulfillment/
RUN dotnet publish backend/Moda.Fulfillment/Moda.Fulfillment.csproj --no-restore -c Release -o /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out .
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Moda.Fulfillment.dll"]
