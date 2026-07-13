# XIV Local Bridge contributor instructions

## Protocol documentation is part of the API

`docs/protocol.md` is the normative public protocol specification. Keep it synchronized with the implementation in the same change.

The following changes **must** update `docs/protocol.md`:

- adding, removing, or renaming an event;
- changing an event payload field, JSON type, enum representation, trigger timing, or semantics;
- adding or changing a request method, its parameters, result, error, or availability status;
- changing the WebSocket URL, authentication, connection lifecycle, message envelope, serialization, ordering, or versioning behavior;
- changing protocol-visible limits, security boundaries, or compatibility guarantees.

Do not document planned methods as implemented. Mark unimplemented protocol sections and methods explicitly. When a breaking change cannot remain backward compatible, increment the protocol version and document the migration impact before merging.

`README.md` is the quick-start document. Keep detailed schemas and field definitions in `docs/protocol.md`, and link to that specification instead of duplicating it in the README.
