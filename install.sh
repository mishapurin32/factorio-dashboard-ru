#!/usr/bin/env bash
set -euo pipefail

REPO_URL="https://github.com/mishapurin32/factorio-dashboard-ru.git"
INSTALL_DIR="/opt/fdash"
DEFAULT_SRC_DIR="/opt/factorio-dashboard-src"
SERVICE_FILE="/etc/systemd/system/fdash.service"

if [[ "${EUID}" -ne 0 ]]; then
  echo "Ошибка: запустите скрипт от root (через sudo)." >&2
  exit 1
fi

for cmd in git python3 node npm dotnet; do
  if ! command -v "$cmd" >/dev/null 2>&1; then
    echo "Ошибка: не найдена утилита '$cmd'. Установите Git, Python 3, Node.js (npm) и .NET SDK." >&2
    exit 1
  fi
done

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" 2>/dev/null && pwd || true)"
if [[ -n "$SCRIPT_DIR" && -f "$SCRIPT_DIR/FactorioDashboard.sln" ]]; then
  SRC_DIR="$SCRIPT_DIR"
  echo "==> Используем локальный репозиторий: $SRC_DIR"
else
  SRC_DIR="$DEFAULT_SRC_DIR"
  if [[ -d "$SRC_DIR/.git" ]]; then
    echo "==> Обновляем исходники в $SRC_DIR..."
    git -C "$SRC_DIR" fetch origin
    git -C "$SRC_DIR" reset --hard origin/main
  else
    echo "==> Клонируем репозиторий в $SRC_DIR..."
    rm -rf "$SRC_DIR"
    git clone "$REPO_URL" "$SRC_DIR"
  fi
fi

echo "==> [1/4] Сборка фронтенда (React + Vite)..."
cd "$SRC_DIR/web"
if [[ -f package-lock.json ]]; then
  npm ci
else
  npm install
fi
npm run build

echo "==> [2/4] Сборка .NET API..."
ARCH="$(uname -m)"
RID="linux-x64"
[[ "$ARCH" == "aarch64" || "$ARCH" == "arm64" ]] && RID="linux-arm64"

rm -rf "$SRC_DIR/publish"
dotnet publish "$SRC_DIR/src/Fdash.Api/Fdash.Api.csproj" \
  -c Release -r "$RID" --self-contained true \
  /p:PublishSingleFile=true -o "$SRC_DIR/publish"

echo "==> [3/4] Упаковка мода Factorio..."
MOD_ZIP_NAME="$(python3 - << PY
import json, os, zipfile

mod_dir = os.path.join("$SRC_DIR", "mod", "fdash-exporter")
with open(os.path.join(mod_dir, "info.json"), "r", encoding="utf-8") as f:
    info = json.load(f)

folder = f"{info['name']}_{info['version']}"
zip_name = f"{folder}.zip"
zip_path = os.path.join("$SRC_DIR", "publish", zip_name)

with zipfile.ZipFile(zip_path, "w", zipfile.ZIP_DEFLATED) as zf:
    for root, _, files in os.walk(mod_dir):
        for file in files:
            full_path = os.path.join(root, file)
            rel_path = os.path.relpath(full_path, mod_dir)
            zf.write(full_path, os.path.join(folder, rel_path))

print(zip_name)
PY
)"

echo "==> [4/4] Развёртывание в $INSTALL_DIR..."
id -u factorio >/dev/null 2>&1 || useradd -r -s /usr/sbin/nologin -d "$INSTALL_DIR" factorio
mkdir -p "$INSTALL_DIR/wwwroot"

if systemctl is-active --quiet fdash; then
  systemctl stop fdash
fi

cp -f "$SRC_DIR/publish/Fdash.Api" "$INSTALL_DIR/Fdash.Api"
chmod +x "$INSTALL_DIR/Fdash.Api"
find "$SRC_DIR/publish" -maxdepth 1 -name '*.so' -exec cp -f {} "$INSTALL_DIR/" \;
[[ -f "$SRC_DIR/publish/appsettings.json" ]] && cp -f "$SRC_DIR/publish/appsettings.json" "$INSTALL_DIR/appsettings.json"

find "$INSTALL_DIR/wwwroot" -mindepth 1 -delete
cp -r "$SRC_DIR/publish/wwwroot/"* "$INSTALL_DIR/wwwroot/"
cp -f "$SRC_DIR/publish/$MOD_ZIP_NAME" "$INSTALL_DIR/wwwroot/$MOD_ZIP_NAME"

if [[ -d "/opt/factorio/mods" ]]; then
  MODS_OWNER="$(stat -c '%U:%G' /opt/factorio/mods)"
  rm -f /opt/factorio/mods/fdash-exporter_*.zip
  cp -f "$SRC_DIR/publish/$MOD_ZIP_NAME" "/opt/factorio/mods/$MOD_ZIP_NAME"
  chown "$MODS_OWNER" "/opt/factorio/mods/$MOD_ZIP_NAME"
  echo "==> Мод установлен в /opt/factorio/mods/$MOD_ZIP_NAME"
fi

chown -R factorio:factorio "$INSTALL_DIR"

if [[ ! -f "$SERVICE_FILE" ]]; then
  cat << 'UNIT' > "$SERVICE_FILE"
[Unit]
Description=Factorio Dashboard
After=network.target

[Service]
Type=simple
User=factorio
WorkingDirectory=/opt/fdash
Environment="HOME=/opt/fdash"
Environment="DOTNET_BUNDLE_EXTRACT_BASE_DIR=/opt/fdash/.net"
Environment="ASPNETCORE_URLS=http://0.0.0.0:5000"
Environment="Collector__Transport=File"
Environment="Collector__ScriptOutputPath=/opt/factorio/script-output"
Environment="Icons__Enabled=true"
Environment="Icons__FactorioDataPath=/opt/factorio/data"
Environment="Icons__ModsPath=/opt/factorio/mods"
Environment="Icons__DataRawDumpPath=/opt/factorio/script-output/data-raw-dump.json"
ExecStart=/opt/fdash/Fdash.Api --urls http://0.0.0.0:5000
Restart=always

[Install]
WantedBy=multi-user.target
UNIT
  echo "==> Создан systemd-сервис: $SERVICE_FILE"
fi

systemctl daemon-reload
systemctl enable --now fdash

HOST_IP="$(hostname -I 2>/dev/null | awk '{print $1}')"
echo ""
echo "Готово! Дашборд запущен: http://${HOST_IP:-localhost}:5000"
echo "Архив мода: http://${HOST_IP:-localhost}:5000/${MOD_ZIP_NAME}"
