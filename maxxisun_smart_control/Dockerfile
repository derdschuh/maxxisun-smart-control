FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble

ENV SMARTCONTROL_DATA=/data \
    TZ=Europe/Berlin \
    DOTNET_EnableDiagnostics=0

COPY app/ /app/
WORKDIR /app
ENTRYPOINT ["dotnet", "MaxxisunSmartControl.dll"]

LABEL \
  io.hass.version="1.1.5" \
  io.hass.type="app" \
  io.hass.arch="aarch64|amd64"
