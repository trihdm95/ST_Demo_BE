FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /source
COPY Directory.Build.props Directory.Packages.props NuGet.Config ./
COPY src/Commerce.Domain/Commerce.Domain.csproj src/Commerce.Domain/
COPY src/Commerce.Application/Commerce.Application.csproj src/Commerce.Application/
COPY src/Commerce.Infrastructure/Commerce.Infrastructure.csproj src/Commerce.Infrastructure/
COPY src/Commerce.Api/Commerce.Api.csproj src/Commerce.Api/
COPY src/Commerce.Worker/Commerce.Worker.csproj src/Commerce.Worker/
RUN dotnet restore src/Commerce.Api && dotnet restore src/Commerce.Worker
COPY src/ src/

FROM build AS api-build
RUN dotnet publish src/Commerce.Api --no-restore -c Release -o /publish

FROM build AS worker-build
RUN dotnet publish src/Commerce.Worker --no-restore -c Release -o /publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS api
WORKDIR /app
COPY --from=api-build /publish/ .
RUN mkdir -p /app/images && chown $APP_UID /app/images
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Commerce.Api.dll"]

FROM mcr.microsoft.com/dotnet/runtime:10.0 AS worker
WORKDIR /app
COPY --from=worker-build /publish/ .
USER $APP_UID
ENTRYPOINT ["dotnet", "Commerce.Worker.dll"]
