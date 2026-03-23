FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/Futuros.Bot/Futuros.Bot.csproj src/Futuros.Bot/
RUN dotnet restore src/Futuros.Bot/Futuros.Bot.csproj
COPY src/ src/
RUN dotnet publish src/Futuros.Bot/Futuros.Bot.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/runtime:10.0
WORKDIR /app
COPY --from=build /app .

# Directorio para datos persistentes (montar volumen aqui)
RUN mkdir -p /app/data

ENTRYPOINT ["dotnet", "Futuros.Bot.dll", "live", "5"]
