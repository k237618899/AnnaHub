FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

COPY ["src/AnnaHub.Contracts/AnnaHub.Contracts.csproj", "src/AnnaHub.Contracts/"]
COPY ["src/AnnaHub.Core/AnnaHub.Core.csproj", "src/AnnaHub.Core/"]
COPY ["src/AnnaHub.Server/AnnaHub.Server.csproj", "src/AnnaHub.Server/"]
RUN dotnet restore "src/AnnaHub.Server/AnnaHub.Server.csproj"

COPY src/ src/
RUN dotnet publish "src/AnnaHub.Server/AnnaHub.Server.csproj" -c Release -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app

RUN apt-get update && apt-get install -y --no-install-recommends \
    ffmpeg \
    ca-certificates \
    curl \
    unzip \
    && curl -fsSL https://rclone.org/install.sh | bash \
    && rm -rf /var/lib/apt/lists/*

ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080

COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "AnnaHub.Server.dll"]
