FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY backend/Moda.Api/Moda.Api.csproj backend/Moda.Api/
RUN dotnet restore backend/Moda.Api/Moda.Api.csproj
COPY backend/Moda.Api/ backend/Moda.Api/
COPY backend/Infrastructure/ backend/Infrastructure/
RUN dotnet publish backend/Moda.Api/Moda.Api.csproj --no-restore -c Release -o /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out .
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Moda.Api.dll"]
