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

# ffmpeg (conversão para MP3 192 kbps) + yt-dlp oficial pinado com checksum
# (o pacote apt do Debian fica defasado e é recusado pelo YouTube rapidamente).
RUN apt-get update \
    && apt-get install -y --no-install-recommends ffmpeg curl ca-certificates \
    && curl -fsSL -o /usr/local/bin/yt-dlp "https://github.com/yt-dlp/yt-dlp/releases/download/2026.12.12/yt-dlp_linux" \
    && echo "57fb976d662123be366065e364f0f4a8924007c2988c7b1ca3b309201333cc7a  /usr/local/bin/yt-dlp" | sha256sum -c - \
    && chmod +x /usr/local/bin/yt-dlp \
    && rm -rf /var/lib/apt/lists/*

ENV ASPNETCORE_URLS=http://+:8080
ENV DOTNET_RUNNING_IN_CONTAINER=true

COPY --from=publish /app/publish .
ENTRYPOINT ["dotnet", "Listen.Api.dll"]