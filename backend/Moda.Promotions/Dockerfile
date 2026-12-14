FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY backend/Moda.Promotions/Moda.Promotions.csproj backend/Moda.Promotions/
RUN dotnet restore backend/Moda.Promotions/Moda.Promotions.csproj
COPY backend/Moda.Promotions/ backend/Moda.Promotions/
COPY backend/Infrastructure/ backend/Infrastructure/
RUN dotnet publish backend/Moda.Promotions/Moda.Promotions.csproj --no-restore -c Release -o /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out .
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Moda.Promotions.dll"]
