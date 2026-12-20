# Stage 1: Build Angular SPA
FROM node:22-alpine AS angular-build
WORKDIR /app/ui
COPY src/credex-ui/package*.json ./
RUN npm ci
COPY src/credex-ui/ ./
RUN npm run build -- --configuration=production

# Stage 2: Build .NET API
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS dotnet-build
WORKDIR /app/src
COPY src/Credex.Api/*.csproj ./Credex.Api/
RUN dotnet restore ./Credex.Api/Credex.Api.csproj
COPY src/Credex.Api/ ./Credex.Api/
RUN dotnet publish ./Credex.Api/Credex.Api.csproj -c Release -o /app/publish --no-restore

# Stage 3: Runtime Image for Cloud Run
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080

COPY --from=dotnet-build /app/publish .
# Modern Angular builds output static assets to dist/<project-name>/browser
COPY --from=angular-build /app/ui/dist/credex-ui/browser ./wwwroot/

ENTRYPOINT ["dotnet", "Credex.Api.dll"]