# Nebula-Jellyfin-Plugin

<p align="center"><img src="assets/nebula-logo.png" width="420" alt="Nebula Hub"></p>

Plugin nativo para Jellyfin (`12.4+`, `.NET 10`) que integra el catálogo **Nebula** de forma plug & play directamente dentro de Jellyfin:

- **Sincronización automática**: mantiene el catálogo actualizado mediante una tarea programada en Jellyfin o bajo demanda desde el panel del plugin.
- **Exportación `.strm` incremental**: organiza `movies/` y `tvshows/` con agrupación de versiones alternativas por calidad e idioma, limpia archivos huérfanos y refresca las bibliotecas al finalizar.
- **Reproducción integrada**: resuelve enlaces con **Real-Debrid** y/o **1fichier** (con caché integrada y cambio automático entre mirrors), en modo **Stream Proxy** (recomendado: todo el tráfico hacia el proveedor sale desde la IP del servidor) o **Redirección 302**.
- **Plug & Play**: no requiere servicios externos ni configuración manual de claves del catálogo.

## Instalación

En Jellyfin:

```text
Panel → Plugins → Repositorios → +
https://raw.githubusercontent.com/GitCorion/Nebula-Jellyfin-Plugin/main/manifest.json
```

1. Instala **Nebula** desde el catálogo de plugins y reinicia Jellyfin.
2. Ve a **Panel → Plugins → Nebula** y configura:
   - **API Key de Real-Debrid** (y opcionalmente **1fichier Premium**).
   - **Ruta para los `.strm`** (opcional; si la dejas vacía usa la carpeta de datos del plugin).
   - **Modo de reproducción** (`Stream Proxy` recomendado o `Redirección 302`).
3. Guarda los cambios y pulsa **Sincronizar catálogo ahora** (o espera a la tarea programada *Sincronizar catálogo Nebula*).
4. Añade tus bibliotecas en Jellyfin apuntando a `<ruta>/movies` (Películas) y `<ruta>/tvshows` (Series).

## Compilar y publicar release

Al hacer push de un tag `v*` (por ejemplo `v1.0.0.3`), el workflow [release.yml](.github/workflows/release.yml) compila en `Release`, empaqueta `nebula_<version>.zip`, actualiza [manifest.json](manifest.json) en `main` con el checksum MD5 y publica la Release en GitHub.

Para empaquetar en local:

```bash
./build-package.sh 1.0.0.3
```
