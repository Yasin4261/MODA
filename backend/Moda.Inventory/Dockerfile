FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY backend/Moda.Inventory/Moda.Inventory.csproj backend/Moda.Inventory/
RUN dotnet restore backend/Moda.Inventory/Moda.Inventory.csproj
COPY backend/Moda.Inventory/ backend/Moda.Inventory/
COPY backend/Infrastructure/ backend/Infrastructure/
RUN dotnet publish backend/Moda.Inventory/Moda.Inventory.csproj --no-restore -c Release -o /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out .
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Moda.Inventory.dll"]
