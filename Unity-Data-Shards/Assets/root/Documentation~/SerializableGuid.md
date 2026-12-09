# Serializable Guid

Struct: `SerializableGuid` (namespace `Saesentsessis.Persistence.Core`), converted from a `System.Guid` or computed
from a string with `SerializableGuidExtensions.Compute`

A 128-bit id that Unity can serialize. Every [shard](IDataShard.md) is identified by one, and saves, layouts and
[ShardStore](ShardStore.md) look shards up by it.

## Overview

`System.Guid` isn't serializable by Unity. `SerializableGuid` holds the same 16 bytes as two `ulong` fields (`head`
and `tail`), which Unity serializes, and has the same memory layout as `Guid`, so converting between the two is a
reinterpretation, not a parse.

```csharp
using System;
using Saesentsessis.Persistence;
using Saesentsessis.Persistence.Core;

SerializableGuid random = Guid.NewGuid();                            // implicit from Guid
SerializableGuid named  = SerializableGuidExtensions.Compute("player"); // the same for the same string
Guid back = named;                                                   // implicit to Guid

var text = named.ToString();                                         // 32 lowercase hex digits
SerializableGuid.TryParse(text, out var parsed);
```

- **It is blittable.** No references and no allocation, so it can live in native containers and be used as a
  dictionary key (`ShardStore` indexes shards by it).
- **`Empty`** (and `default`) is all zeros, equal to `Guid.Empty`. Two shards left at the default id collide.
- **Equality and hashing** agree with `Guid`: `Equals(Guid)` compares the same bytes, and `GetHashCode()` is
  `Guid`'s hash.
- **Ordering** (`CompareTo`) compares `Head`, then `Tail`, as unsigned numbers. It is stable and cheap, but it isn't
  `Guid`'s ordering.

### Text form

`ToString()` writes `Guid`'s `"N"` format: 32 lowercase hex digits, no dashes. `TryFormatHex(Span<char>, out int)`
writes the same text into a buffer without allocating (it needs 32 chars and fails on a shorter buffer). `TryParse`,
with a `string` or a `ReadOnlySpan<char>`, accepts every format `Guid.TryParse` accepts (`N`, `D`, `B`, `P`), in either
case; on failure it returns `false` and `Empty`.

The JSON serializers that write the id as text use this form (see [Serializers](Serializers.md#serializableguid-on-the-wire)).

## Scripting

| Member                                                                                         | Description                                                          |
|------------------------------------------------------------------------------------------------|----------------------------------------------------------------------|
| `SerializableGuid(ulong head, ulong tail)`                                                     | Creates an id from its two halves.                                   |
| `Empty`                                                                                        | The all-zero id.                                                     |
| `Head`, `Tail`                                                                                 | The first and last 8 bytes, as `ulong`s.                             |
| `implicit operator Guid` / `implicit operator SerializableGuid`                                | Converts to and from `System.Guid` without changing a byte.          |
| `Equals(SerializableGuid)`, `Equals(Guid)`, `==`, `!=`                                         | Compares all 16 bytes.                                               |
| `CompareTo(SerializableGuid)`                                                                  | Orders by `Head`, then `Tail`, unsigned.                             |
| `ToString()`                                                                                   | 32 lowercase hex digits (`Guid`'s `"N"` format). Allocates a string. |
| `ToString(string format, IFormatProvider)`                                                     | Any `Guid` format.                                                   |
| `TryFormatHex(Span<char>, out int charsWritten)`                                               | Writes the `"N"` form into a buffer without allocating.              |
| `TryParse(string, out SerializableGuid)`, `TryParse(ReadOnlySpan<char>, out SerializableGuid)` | Parses any `Guid` text format.                                       |
| `SerializableGuidExtensions.Compute(string)`, `Compute(ReadOnlySpan<char>)`                    | A deterministic id from a string (see below).                        |

## Ids from strings

`SerializableGuidExtensions.Compute` (namespace `Saesentsessis.Persistence`) hashes the string's UTF-16 characters with
Unity's `Hash128.Compute` and returns the 128-bit hash as the id. The same string gives the same id in every run and
every build, with no table to store.

```csharp
public static class ShardIds
{
    public static readonly SerializableGuid Player    = SerializableGuidExtensions.Compute("player");
    public static readonly SerializableGuid Inventory = SerializableGuidExtensions.Compute("player/inventory");
}
```

Use it for shards that exist once per game or once per known thing (the player, the settings, one shard per level),
and for importers that have to give legacy data the same id on every run. Use `Guid.NewGuid()` for things created at
runtime, and save the id with the shard.

- **The string is the identity.** Changing it (a typo fix, a rename) gives a different id, and the data saved under
  the old one is no longer found. Keep the strings in one place.
- **It is case- and character-exact.** `"Player"` and `"player"` are different ids.
- **It isn't cryptographic.** Don't derive ids from data a player controls when a collision would matter.

## Inspector

A `SerializableGuid` field draws as one line: the id as selectable text, a copy button that puts the 32-digit form on
the clipboard, and a regenerate button that replaces the id with a new random one (`Guid.NewGuid()`). The id can't be
typed in.

> [!WARNING]
> **Regenerating a shard's id orphans its saved data.** Saves find shards by id, so a shard whose id changed loads as a
> new shard, and the blob saved under the old id is no longer read. Regenerate only ids that were never saved, or that
> collided (a duplicated component or asset copies its id along with everything else).

The drawer is `SerializableGuidDrawer` in the package's Editor assembly; it is used for every `SerializableGuid` field
without anything to configure.
