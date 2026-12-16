FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY backend/Moda.Payments/Moda.Payments.csproj backend/Moda.Payments/
COPY backend/Infrastructure/ServiceSecrets.cs backend/Infrastructure/
COPY backend/Infrastructure/ContractOpenApi.cs backend/Infrastructure/
COPY backend/Infrastructure/DatabaseReadinessCheck.cs backend/Infrastructure/
COPY backend/Infrastructure/Observability.cs backend/Infrastructure/
RUN dotnet restore backend/Moda.Payments/Moda.Payments.csproj
COPY backend/Moda.Payments/ backend/Moda.Payments/
RUN dotnet publish backend/Moda.Payments/Moda.Payments.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app/publish .
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Moda.Payments.dll"]
