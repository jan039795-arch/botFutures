#!/bin/bash
# Script para configurar EC2 con el bot de trading
# Ejecutar como: sudo bash setup-ec2.sh

set -e

echo "=== Instalando .NET 10 Runtime ==="
# Agregar el repositorio de Microsoft
wget https://dot.net/v1/dotnet-install.sh -O dotnet-install.sh
chmod +x dotnet-install.sh
./dotnet-install.sh --channel 10.0 --runtime dotnet --install-dir /usr/share/dotnet
ln -sf /usr/share/dotnet/dotnet /usr/bin/dotnet
rm dotnet-install.sh

echo "=== Creando directorio de la app ==="
mkdir -p /opt/futuros/data
mkdir -p /opt/futuros/logs

echo "=== Creando servicio systemd ==="
cat > /etc/systemd/system/futuros-bot.service << 'EOF'
[Unit]
Description=Futuros Trading Bot
After=network.target

[Service]
Type=simple
WorkingDirectory=/opt/futuros
ExecStart=/usr/bin/dotnet Futuros.Bot.dll live 5
Restart=always
RestartSec=30
KillSignal=SIGTERM
TimeoutStopSec=30

# Logging
StandardOutput=append:/opt/futuros/logs/bot.log
StandardError=append:/opt/futuros/logs/bot-error.log

# Seguridad
NoNewPrivileges=true
ProtectSystem=strict
ReadWritePaths=/opt/futuros/data /opt/futuros/logs

[Install]
WantedBy=multi-user.target
EOF

echo "=== Setup completo ==="
echo ""
echo "Pasos siguientes:"
echo "  1. Copia los archivos publicados a /opt/futuros/"
echo "  2. Edita /opt/futuros/appsettings.json con tus API keys"
echo "  3. Ejecuta:"
echo "     sudo systemctl daemon-reload"
echo "     sudo systemctl enable futuros-bot"
echo "     sudo systemctl start futuros-bot"
echo ""
echo "Comandos utiles:"
echo "  sudo systemctl status futuros-bot    # Ver estado"
echo "  sudo journalctl -u futuros-bot -f    # Ver logs en vivo"
echo "  cat /opt/futuros/data/trade_journal.csv  # Ver operaciones"
echo "  cat /opt/futuros/data/bot_state.json     # Ver estado del bot"
echo "  sudo systemctl restart futuros-bot   # Reiniciar"
echo "  sudo systemctl stop futuros-bot      # Detener"
