# AzurIce.Dalamud.Networking

Reusable, read-only network observation primitives for Dalamud plugins in this
repository. The library hooks the decoded Zone packet dispatcher, validates the
IPC header, copies only explicitly filtered fixed-length payloads immediately,
and transfers those copies through a bounded queue. At this dispatcher boundary
the outer frame/segment length is no longer a reliable validation source;
consumers must supply a fixed payload length that they have independently
verified for the selected game version and opcode.

The library deliberately does not expose native packet pointers, parse
game-feature semantics, send or modify traffic, or publish plugin protocol
events. Consumers own game-version/opcode selection and semantic parsing. An
unknown game version should disable the corresponding consumer rather than
guess an opcode.

It builds as `AzurIce.Dalamud.Networking.dll`; consuming plugins reference the
project and package the library as a separate DLL.

## References and acknowledgements

The dispatcher entry point and header layout were cross-checked against
[FFXIVClientStructs](https://github.com/aers/FFXIVClientStructs),
[Dalamud](https://github.com/goatcorp/Dalamud), and
[ECommons Legacy GameNetwork](https://github.com/NightmareXIV/ECommons/blob/master/ECommons/DalamudServices/Legacy/GameNetwork.cs),
[Deucalion](https://github.com/ff14wed/deucalion),
[Machina](https://github.com/ravahn/machina), and the
[FFXIV ACT Plugin](https://github.com/ravahn/FFXIV_ACT_Plugin) informed the
validation and safety boundaries. They are research references, not runtime
dependencies.

We thank the ECommons maintainers for documenting the `PacketDispatcher`
`OnReceivePacket` detour boundary, and the Deucalion maintainers for the
frame/segment/IPC parsing and validation model that informed this library's
separation of responsibilities. The cloned repositories under `E:\repos` are
research checkouts only and are not runtime dependencies.
