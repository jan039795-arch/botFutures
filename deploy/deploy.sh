#!/bin/bash
# Script para publicar y desplegar a EC2
# Uso: bash deploy.sh <EC2_IP> <KEY_FILE>
# Ejemplo: bash deploy.sh 54.123.45.67 ~/.ssh/futuros-key.pem

set -e

EC2_IP=$1
KEY_FILE=$2

if [ -z "$EC2_IP" ] || [ -z "$KEY_FILE" ]; then
    echo "Uso: bash deploy.sh <EC2_IP> <KEY_FILE>"
    echo "Ejemplo: bash deploy.sh 54.123.45.67 ~/.ssh/futuros-key.pem"
    exit 1
fi

SSH="ssh -i $KEY_FILE -o StrictHostKeyChecking=no ec2-user@$EC2_IP"
SCP="scp -i $KEY_FILE -o StrictHostKeyChecking=no"

echo "=== Publicando aplicacion ==="
dotnet publish src/Futuros.Bot/Futuros.Bot.csproj -c Release -r linux-x64 --self-contained -o ./publish

echo "=== Subiendo a EC2 ==="
$SSH "sudo systemctl stop futuros-bot 2>/dev/null || true"
$SSH "sudo mkdir -p /opt/futuros"

# Subir archivos publicados
$SCP -r ./publish/* ec2-user@$EC2_IP:/tmp/futuros/
$SSH "sudo cp -r /tmp/futuros/* /opt/futuros/ && rm -rf /tmp/futuros"
$SSH "sudo chmod +x /opt/futuros/Futuros.Bot"

echo "=== Reiniciando servicio ==="
$SSH "sudo systemctl daemon-reload && sudo systemctl restart futuros-bot"

echo "=== Verificando ==="
sleep 3
$SSH "sudo systemctl status futuros-bot --no-pager"

echo ""
echo "Deploy completado. Comandos utiles:"
echo "  $SSH 'sudo journalctl -u futuros-bot -f'           # Logs en vivo"
echo "  $SSH 'cat /opt/futuros/data/trade_journal.csv'      # Operaciones"
echo "  $SSH 'cat /opt/futuros/data/bot_state.json'         # Estado"

# Limpiar
rm -rf ./publish
