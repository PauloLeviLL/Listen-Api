FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /src

COPY ["Listen.Api/Listen.Api.csproj", "Listen.Api/"]
RUN dotnet restore "./Listen.Api/Listen.Api.csproj"

COPY . .
WORKDIR "/src/Listen.Api"
RUN dotnet build "./Listen.Api.csproj" -c Release -o /app/build

FROM build AS publish
RUN dotnet publish "./Listen.Api.csproj" -c Release -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS final
WORKDIR /app
EXPOSE 8080

# yt-dlp (fallback de resolução de stream) e ffmpeg (pós-processamento do yt-dlp)
RUN apt-get update \
    && apt-get install -y --no-install-recommends yt-dlp ffmpeg \
    && rm -rf /var/lib/apt/lists/*

ENV ASPNETCORE_URLS=http://+:8080
ENV DOTNET_RUNNING_IN_CONTAINER=true

COPY --from=publish /app/publish .
ENTRYPOINT ["dotnet", "Listen.Api.dll"]