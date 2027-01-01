# Search and import CC0 models with an optional Unity editor tool

This example demonstrates asynchronous custom tool registration, bounded downloads
and editor asset import. It runs only in projects where you install it.

1. Install MCP for Unity and Unity's glTFast package (`com.unity.cloud.gltfast`).
2. Copy `HorrdModels.cs` to `Assets/Editor/`. Let Unity recompile, then reconnect
   your MCP client. Confirm `horrd_models` appears in the custom tool list.
3. Try the two calls below, using an ID from the search result.

```sh
unity-mcp editor custom-tool "horrd_models" --params '{"action":"search","query":"induction hob"}'
unity-mcp --timeout 180 editor custom-tool "horrd_models" --params '{"action":"import","id":"universal-home-326-collection7-cc0"}'
```

Search returns up to ten entries in `data.models`. For a broad search such as
`chair`, keep the same query and pass `data.nextOffset` as `offset` and
`data.revision` as `revision` on the next call. Stop when `nextOffset` is null
or absent. If the catalog changes, restart without either parameter.

The import example extends the CLI wait to 180 seconds. Each HTTP fetch can
take up to 60 seconds before Unity processes the GLB. The server transport
can time out earlier (30 seconds by default on the HTTP bridge). After a
timeout, let the Editor finish and check the Project window and Console
before retrying. If the file exists, verify glTFast is installed, then
right-click the GLB and choose **Reimport**. Retry the command only if
no file was saved and the previous operation has finished.

Search sends your query to horrd.com. Use a generic object name without private
project details. Import sends the selected ID, checks the original CC0 record,
length, SHA-256 and GLB references, and saves `Assets/horrd-<id>.glb`.
The result includes the source URL and asset path. Drag the imported model into
a scene to place it. Existing assets are never overwritten. If the importer is
missing, install glTFast and reimport the saved GLB from the Project window.

No key is needed. Downloads share a [public IP quota](https://horrd.com/v1/quota).
This sample accepts self-contained GLBs up to 128 MiB. Buffers and images
can use embedded data URIs. External file paths and remote URLs are rejected.
To check validation offline, copy `HorrdChecks.cs` beside the tool and run
**Tools → Horrd → Run offline checks**. To verify live import, use the commands
above in an empty project and check that the asset opens with mesh renderers.
Repeating the import should leave the original asset unchanged.
