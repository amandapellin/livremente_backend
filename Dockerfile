# Build e publish da API (.NET 10) para hospedagem em container (Koyeb/Render/Cloud Run).
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet restore LivreMente.Api/LivreMente.Api.csproj
RUN dotnet publish LivreMente.Api/LivreMente.Api.csproj -c Release -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_ENVIRONMENT=Production
# Porta padrão do container (Koyeb/Cloud Run usam 8080). Render injeta PORT e o
# Program.cs passa a escutar nela automaticamente.
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "LivreMente.Api.dll"]
