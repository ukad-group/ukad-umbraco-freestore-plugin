# syntax=docker/dockerfile:1

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
WORKDIR /app
EXPOSE 8080
ENV ASPNETCORE_URLS=http://+:8080
ENV ASPNETCORE_ENVIRONMENT=Production

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Freestore.Api/Freestore.Api.csproj Freestore.Api/
COPY Freestore.Data/Freestore.Data.csproj Freestore.Data/
COPY Freestore.Payment/Freestore.Payment.csproj Freestore.Payment/
RUN dotnet restore Freestore.Api/Freestore.Api.csproj
COPY . .
RUN dotnet publish Freestore.Api/Freestore.Api.csproj -c Release -o /app/publish

FROM base AS final
WORKDIR /app
COPY --from=build /app/publish .
RUN mkdir -p /app/uploads
ENTRYPOINT ["dotnet", "Freestore.Api.dll"]
