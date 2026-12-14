#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
DIST_DIR="$ROOT_DIR/dist"
VERSION="${1:-1.0.0.3}"
SOURCE_URL="${2:-https://github.com/GitCorion/Nebula-Jellyfin-Plugin/releases/download/v${VERSION}/nebula_${VERSION}.zip}"

rm -rf "$DIST_DIR"
mkdir -p "$DIST_DIR/pkg"

export HOME="${HOME:-/tmp}"
export DOTNET_CLI_HOME="${DOTNET_CLI_HOME:-/tmp}"
export DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
export DOTNET_CLI_TELEMETRY_OPTOUT=1

dotnet build "$ROOT_DIR/src/Nebula.Jellyfin.Plugin/Nebula.Jellyfin.Plugin.csproj" \
  --no-restore -c Release -p:Version="$VERSION"

BUILD_OUT="$ROOT_DIR/src/Nebula.Jellyfin.Plugin/bin/Release/net10.0"
cp "$BUILD_OUT/Nebula.Jellyfin.Plugin.dll" "$DIST_DIR/pkg/"

ZIP_NAME="nebula_${VERSION}.zip"
ZIP_PATH="$DIST_DIR/$ZIP_NAME"
(cd "$DIST_DIR/pkg" && python3 -m zipfile -c "$ZIP_PATH" Nebula.Jellyfin.Plugin.dll)

CHECKSUM="$(md5sum "$ZIP_PATH" | awk '{print $1}')"
TIMESTAMP="$(date -u +%Y-%m-%dT%H:%M:%SZ)"

cat > "$DIST_DIR/manifest.json" <<EOF
[
  {
    "guid": "7d5b2e44-2b4d-4d6e-9f1a-8c34c910a201",
    "name": "Nebula",
    "overview": "Catálogo Nebula integrado para Jellyfin con exportación .strm y proxy Real-Debrid / 1fichier.",
    "description": "Sincroniza el catálogo Nebula, exporta archivos .strm incrementales y resuelve enlaces con Real-Debrid y 1fichier directamente desde Jellyfin.",
    "owner": "nebula",
    "category": "General",
    "imageUrl": "https://raw.githubusercontent.com/GitCorion/Nebula-Jellyfin-Plugin/main/assets/nebula-logo.png",
    "versions": [
      {
        "version": "${VERSION}",
        "changelog": "Release ${VERSION}.",
        "targetAbi": "12.4.0.0",
        "sourceUrl": "${SOURCE_URL}",
        "checksum": "${CHECKSUM}",
        "timestamp": "${TIMESTAMP}"
      }
    ]
  }
]
EOF

echo "Paquete generado: $ZIP_PATH (md5: $CHECKSUM)"
echo "Manifiesto generado: $DIST_DIR/manifest.json"
