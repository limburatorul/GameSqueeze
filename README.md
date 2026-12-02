# GameSqueeze

Windows app that compresses installed games with the built-in WOF compression (the same as `compact /EXE`), so they take less disk space and still run normally.

- Finds Steam, Epic, GOG, Battle.net, Ubisoft and Xbox games, plus your own folders (ROMs too)
- Estimates the gain before compressing; results are cached
- Queue, idle-only mode, tray icon, notifications
- Recompresses games after updates
- Updates itself from GitHub Releases

Games on network drives cannot be compressed (Windows does not support WOF over SMB).

## Build

```
dotnet publish -c Release -r win-x64 --self-contained true -o publish
```

Then compile `installer/GameSqueeze.iss` with Inno Setup 6.
