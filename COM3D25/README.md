# Maid Fiddler Core — COM3D2.5 adaptation

COM3D2.5 (engine 3.49.6 / Unity 2022.3) adaptation of Maid Fiddler Core.

Based on [COM3D2.MaidFiddler](https://github.com/ghorsington/COM3D2.MaidFiddler) by ghorsington (MIT).
Original GUI is unchanged; this is only the game-side plugin.

## What changed

- Rebuilt as a native BepInEx 5 + Harmony 2 plugin (`COM3D25.MaidFiddler.dll`).
- Replaces legacy Patcher/Sybaris injection with Harmony patches.
- Unity 2022: `Texture2D.EncodeToPNG()` -> `ImageConversion.EncodeToPNG()`.
- Named pipe framing: keeps `nOutBufferSize = 0, nInBufferSize = 1024` and writes length + payload as two separate writes to match the original Qt GUI's unbuffered reads.
- Runs on 64-bit .NET Framework 4.x; removed dynamic-assembly reliance where needed.
- Added connection state guard to avoid pipe disconnect races.

## Installation

1. Copy `COM3D25.MaidFiddler.dll` and `MsgPack.dll` to `<COM3D2.5>/BepInEx/plugins/`.
2. Start the game and load a save.
3. Run the original `MaidFiddlerGUI` (not included).

Back up saves before editing values.

## Build

Source: `COM3D25.MaidFiddler.cs` (single file, MIT). Build against the game's `Assembly-CSharp.dll`, `UnityEngine`, `BepInEx 5.4.21`, `0Harmony 2.9`, and `MsgPack.dll` (from upstream `Core/Libs`).

## Verification

RPC round-trip and external GUI connection tested on COM3D2.5 v3.49.6: Ping, GetGameInfo, GetAllStockMaidsBasic, SelectActiveMaid, maid/player property write-read-restore. See `test_rpc.py` (remove/install msgpack as needed).

## License

MIT. Original code Copyright (c) 2018 Geoffrey Horsington. COM3D2.5 modifications 2026. See `../LICENSE`.
