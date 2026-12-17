FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY backend/Moda.Engagement/Moda.Engagement.csproj backend/Moda.Engagement/
RUN dotnet restore backend/Moda.Engagement/Moda.Engagement.csproj
COPY backend/Moda.Engagement/ backend/Moda.Engagement/
COPY backend/Infrastructure/ backend/Infrastructure/
RUN dotnet publish backend/Moda.Engagement/Moda.Engagement.csproj --no-restore -c Release -o /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /out .
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Moda.Engagement.dll"]
