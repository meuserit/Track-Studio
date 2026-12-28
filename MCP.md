# MCP server

Track Studio has a built-in [MCP](https://modelcontextprotocol.io) server. An AI client (Claude Code, Claude Desktop and others) can work in the running editor through it: open and save courses, read and change the outliner tree, place objects, paths and areas, run menu items, and look at the viewport.

The server runs inside the editor, so it works on what the window shows. It listens on this computer only:

```
http://127.0.0.1:8765/mcp
```

The address is also under Help in the main menu; a click copies it.

## Connect

Start Track Studio, then add the server to the client.

Claude Code:

```
claude mcp add --transport http track-studio http://127.0.0.1:8765/mcp
```

Clients that only start servers as a program (stdio) use the bridge. It starts the editor if it is not running:

```json
{
  "mcpServers": {
    "track-studio": {
      "command": "C:\\path\\to\\TrackStudio.exe",
      "args": ["--mcp-stdio"]
    }
  }
}
```

## Options

| Option | Effect |
| --- | --- |
| `--mcp-port=N` | Listen on port N in place of 8765. With `--mcp-stdio`: the port of the editor to reach. |
| `--no-mcp` | Do not start the server. |
| `TRACKSTUDIO_MCP_PORT` | Environment variable, same as `--mcp-port`. |

## Tools

| Area | Tools |
| --- | --- |
| Files | `get_status`, `open_file`, `new_file`, `save`, `save_project`, `close_workspaces` |
| Outliner | `list_nodes`, `get_node`, `set_node`, `select_nodes`, `delete_nodes` |
| Menus and dialogs | `list_menus`, `invoke_menu`, `dialog_respond` |
| Viewport | `screenshot`, `get_camera`, `set_camera` |
| Course | `set_editor_mode`, `list_map_tools`, `set_map_tool`, `search_map_objects`, `add_map_object`, `add_area`, `add_path`, `get_course_data` |
| Collision | `import_collision` |
| Real roads | `gis_import`, `gis_list_roads`, `gis_route`, `gis_export_model`, `gis_add_route_paths` |
| Real land and buildings | `geo_sources`, `gis_export_scene` |
| Textures | `import_textures` |
| Other | `undo`, `redo`, `get_log`, `get_settings`, `set_game_paths`, `inspect`, `set_value` |

A node is named by its id (`node_123`) or by its path of headers (`course_muunt.byaml/Objects/Map Objects/Coin`).

Whatever has no tool of its own is reached through the menus (`invoke_menu`) or by reflection (`inspect`, `set_value`).

## Real roads (GIS import)

A course can be made from real roads.

Sources of `gis_import`:

- OpenStreetMap, by place name (`place`), by centre and radius, or by bounding box. The roads come from the Overpass API, the place from Nominatim.
- A file or web address in OpenStreetMap XML (`.osm`), Overpass JSON, GeoJSON, GPX or KML.
- An Overpass query of your own.

Heights are optional: from the file (GPX, GeoJSON, KML), or from an elevation service (Open-Elevation, or Open Topo Data if that does not answer). Without heights the course is flat.

The steps:

1. `gis_import`, for example `{"place": "Hockenheimring", "radius_m": 1500, "kinds": ["raceway"]}`.
2. `gis_list_roads` and `gis_route` to choose the route: one road by name, or waypoints `[[lat, lon], ...]` with `closed` for a circuit.
3. `gis_export_model` writes the model (`.dae`) and one small texture per material.
4. `new_file` with `model_path` set to the model.
5. `import_textures` with the list of textures.
6. `import_collision` with the same `.dae`.
7. `gis_add_route_paths` lays the lap, enemy and item paths along the route and moves the start there.

The scale is an estimate to adjust: 20 game units per metre, and roads 2.5 times as wide as in reality (`units_per_meter`, `width_scale`).

What `gis_export_model` does not make: land, buildings (see below), scenery, kerbs, banked or tunnelled roads. Roads that cross on bridges meet at the same height on a flat course. With heights there is no ground below the roads.

The import sends the place name or the coordinates of the area to the services named above, and nothing else. Data from OpenStreetMap is under the ODbL licence: a course made from it must credit "© OpenStreetMap contributors".

## Real land and buildings (geodata services)

`gis_export_scene` takes the place of `gis_export_model` in step 3. It puts the roads on the real terrain, lays the aerial image over it, and adds the buildings.

| | Official data | Else |
|---|---|---|
| Aerial images | All 16 German states; Netherlands, Austria, Switzerland, France, Spain, Czechia, Slovenia, Flanders, Wallonia, USA, Japan, New South Wales | Sentinel-2, 10 m per pixel |
| Terrain | NW, BY, BW, HE, NI, MV, BB, BE; France, USA | Worldwide terrain tiles, about 30 m, uneven in cities |
| Buildings | LoD2 models with roof shapes: NW, BY, BW, RP, NI, MV, BB, BE | Outlines of OpenStreetMap with flat roofs |
| Photos of the walls (`facades: mesh`) | NW, from the 3D mesh of the Digitaler Zwilling | Drawn windows |

The region is looked up from the place, or given with `region` (`DE-NW`, `FR`). `geo_sources` lists the services and their licences, or those for one place. The result of `gis_export_scene` names the sources used under `sources`: **a course made from them must credit them as given there.** What failed or was left out is under `warnings`.

More services: a file `Lib/GeoSources.json` next to the program, in the form of `Track Studio/src/Mcp/Gis/GeoSources.json`, is read first. Types: `wms`, `xyz`, `arcgis-map`, `arcgis-image` (images); `wcs`, `tiles`, `stac`, `arcgis-image`, `wms-bil`, `terrarium` (terrain); `citygml`, `stac`, `osm` (buildings); `i3s` (mesh). Files on disk are taken with `terrain_files` (GeoTIFF, x y z) and `building_files` (CityGML).

Good to know:

- Keep the area small: a route with `corridor_m`, and `max_textures`, `resolution_m`, `max_buildings`.
- In towns take `width_scale` 1.25 with `units_per_meter` 40. Buildings that stand in the widened road are left out.
- Collision: `import_collision` makes `Ground...` offroad and `Wall...` a wall by itself.
- The photos of `facades: mesh` were taken from the air: good from some distance, blurred close up and in narrow lanes.
- Roads tagged `bridge` run straight from one end to the other. Tunnels follow the terrain on top.
- Building files can be large (up to 160 MB per tile in Bavaria and Rhineland-Palatinate). Downloads are kept for 30 days in the temporary folder `TrackStudio-gis`.
- Only the coordinates of the area are sent to the services.

## Dialogs

A tool call never waits for a file dialog or a message box. The answers are given with the call, in `dialogs`, in the order the dialogs open: a path for a file or folder dialog, `yes` or `no` for a question. Without an answer a file dialog is cancelled and a question is answered with no. The result lists every dialog under `native_dialogs`.

## Limits

- One call runs at a time, on the UI thread, at the start of a frame. The window must not be minimized for `screenshot`.
- Only programs on this computer can connect. There is no password: any local program can use the server while the editor runs. Start with `--no-mcp` to turn it off.
- Nothing is written to disk before `save` or `save_project`. `close_workspaces` discards unsaved changes.
