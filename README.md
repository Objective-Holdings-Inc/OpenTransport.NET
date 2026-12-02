# OpenTransport.NET

The .NET implementation of [OpenTransport](https://github.com/Objective-Holdings-Inc/OpenTransport):
strict, hard-coded serialization (MessagePack and JSON), the server pipeline, the client and the
generators. Fully Native AOT compatible; usable as a library built into other projects.

Status: **pre-alpha, private**. Nothing is published.

## Layout

| Path | What |
| --- | --- |
| `src/OpenTransport.Serialization` | the strict readers and writers for every slot kind (no options), the IEEE number types, the vector runner support |
| `src/OpenTransport.Serialization.Generator` | the build-time generator of the strict JSON and MessagePack codecs of `[DataContract]` types (analyzer-only package) |
| `src/OpenTransport.ClientGenerator` | `opentransport-gen`: the C# contract types (immutable records) of a catalog, for the generator above; see its README |
| `tests/` | TUnit tests, the shared vector runner, `AotSmoke` |
| `DESIGN-LOCK.md` | decisions that change only with the owner's say-so |

The spec, the slot table and the vectors live in the sibling repository `OpenTransport`
(`/repos/OpenTransport` beside this clone; the vector runner finds it through the `OPENTRANSPORT_SPEC`
environment variable or the sibling folder).

## Build

```text
dotnet tool restore
dotnet csharpier check .
dotnet build
dotnet test
```

GitHub Actions are disabled by the owner for now; every gate runs locally. Licence: MIT.
