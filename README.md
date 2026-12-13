# Nebula-Jellyfin-Plugin

<p align="center"><img src="assets/nebula-logo.png" width="420" alt="Nebula Hub"></p>

Plugin nativo de Jellyfin (`12.4+`, `.NET 10`) que integra el catálogo cifrado **Nebula** directamente en Jellyfin, sin depender de Python ni de servicios externos:

- **Sincronización del catálogo**: descarga `key.json` (Ed25519), el manifiesto y los objetos cifrados (`nbx/*`, HMAC-SHA256, AES-128-CTR, `zlib`) y genera la base SQLite compatible.
- **Exportación `.strm` incremental**: crea `movies/` y `tvshows/` con versiones alternativas, limpia huérfanos y refresca las bibliotecas de Jellyfin al terminar.
- **Proxy integrado (`/Nebula/Play`)**: resuelve enlaces con **Real-Debrid** y **1fichier** (caché en memoria + SQLite `nebula_proxy.db`) y sirve en modo **Stream Proxy** (1 sola IP hacia Real-Debrid) o **Redirect 302**.
- **Compatible con Medusa y clientes estándar**: expone `/Nebula/*` sin colisionar con `/Medusa/*`, e incluye `NebulaStartupFilter` para reescribir `/Videos/{id}/stream` → `.mkv` en ítems `.strm`.

## Instalación desde repositorio de plugins de Jellyfin

En Jellyfin:

```text
Panel → Plugins → Repositorios → +
https://raw.githubusercontent.com/GitCorion/Nebula-Jellyfin-Plugin/main/manifest.json
```

Instala **Nebula**, reinicia Jellyfin y configura en **Panel → Plugins → Nebula**:
1. **Ruta donde escribir los `.strm`**
2. **Ruta de la base de datos SQLite** (opcional; por defecto usa la carpeta de datos del plugin)
3. **API Key de Real-Debrid** (y opcionalmente 1fichier)
4. **Modo de reproducción** (`Stream Proxy` recomendado o `Redirect 302`)

## Compilar y publicar release (GitHub Actions)

Al hacer push de un tag `v*` (por ejemplo `v1.0.0.0`), el workflow [release.yml](.github/workflows/release.yml) compila en `Release`, empaqueta `nebula_<version>.zip`, actualiza [manifest.json](manifest.json) en `main` con el checksum MD5 y publica la Release en GitHub.

Para empaquetar en local:

```bash
./build-package.sh 1.0.0.0
```
