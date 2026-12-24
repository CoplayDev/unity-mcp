# Search and import CC0 models with an optional Unity editor tool

This example demonstrates asynchronous custom tool registration, bounded downloads
and editor asset import. It runs only in projects where you install it.

1. Install MCP for Unity and Unity's glTFast package (`com.unity.cloud.gltfast`).
2. Copy `HorrdModels.cs` to `Assets/Editor/`. Let Unity recompile, then reconnect
   your MCP client. Confirm `horrd_models` appears in the custom tool list.
3. Try the two calls below, using an ID from the search result.

```sh
unity-mcp editor custom-tool "horrd_models" --params '{"action":"search","query":"induction hob"}'
unity-mcp editor custom-tool "horrd_models" --params '{"action":"import","id":"universal-home-326-collection7-cc0"}'
```

Search sends your query to horrd.com. Use a generic object name without private
project details. Import sends the selected ID, checks the original CC0 record,
length, SHA-256 and GLB references, and saves `Assets/horrd-<id>.glb`.
The result includes the source URL and asset path. Drag the imported model into
a scene to place it. Existing assets are never overwritten. If the importer is
missing, install glTFast and reimport the saved GLB from the Project window.

No key is needed. Downloads share a [public IP quota](https://horrd.com/v1/quota).
This sample accepts self-contained GLBs up to 128 MiB.
To check validation offline, copy `HorrdChecks.cs` beside the tool and run
**Tools → Horrd → Run offline checks**. To verify live import, use the commands
above in an empty project and check that the asset opens with mesh renderers.
Repeating the import should leave the original asset unchanged.
