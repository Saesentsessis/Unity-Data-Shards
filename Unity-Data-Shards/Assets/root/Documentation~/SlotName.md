# Slot Names

Class: `SlotName` (namespace `Saesentsessis.Persistence.Core`)

A slot name becomes a file name or a storage key. Names you write in code (`"slot-1"`, `"autosave"`) need nothing
special. A name a **player** types does: `What now?` can't be a file on Windows, and `Hero` and `hero` are one file
there but two on Android. `SlotName` turns any typed name into a slot that works everywhere, and back.

## Overview

```csharp
using Saesentsessis.Persistence.Core;

// Saving under the name the player typed:
if (SlotName.TryCreate(input.text, out string slot, out SlotNameError error) == false)
{
    ShowMessage(error);          // Empty, TooLong or InvalidCharacter
    return;
}

await manager.SaveAsync(slot, store);

// The load screen shows the names again:
foreach (SaveSlotInfo info in slots)
    AddRow(SlotName.TryGetName(info.Slot, out string name) ? name : info.Slot);
```

- **Every name works**: spaces, punctuation, any script, emoji. Only control characters (tabs, line breaks) and broken
  text are refused.
- **Two names never share a slot**, so one player's save can't replace another's. That includes names that differ only
  by letter case.
- **White space around the name is trimmed**; everything else comes back exactly.
- **The slot holds only `a-z`, `0-9`, `-` and `_`**, which every storage takes and no file system changes.
- **Reserved names are safe**: `con` and `nul` (devices on Windows), `old`, `meta` and backup names
  ([kept versions](SlotVersions.md)), and names shaped like a [multi-file](MultiFileSaveLayout.md) shard file.

`SlotName` doesn't tell you whether the slot is taken: two characters both called `Hero` are the same name. Ask
`SaveManager.ExistsAsync(slot)` before you save a new one.

> [!TIP]
> The name can also live in the save's [metadata file](SlotMetadata.md), under a slot name you generate. Do that when
> players may rename a save, or when names can be longer than the limits below.

## Scripting

| Member                                | Description                                                                                                                     |
|---------------------------------------|---------------------------------------------------------------------------------------------------------------------------------|
| `TryCreate(name, out slot)`           | The slot for a typed name; false when it can't be one. Takes a string or a `ReadOnlySpan<char>`.                                |
| `TryCreate(name, out slot, out error)` | The same, saying why not: `SlotNameError.Empty`, `TooLong` or `InvalidCharacter`.                                              |
| `TryGetName(slot, out name)`          | The name a slot was made from. False for a slot `TryCreate` wouldn't have made (`Slot1`, `saves/hero`): show the slot itself.    |
| `MaxLength`                           | 128: the longest slot. A longer one is `TooLong`.                                                                               |
| `SafeNameLength`                      | 21: a name this long always fits, in any script. Use it as the text field's limit.                                              |

The slots contain no `/`, so you can put them under a prefix of your own (`"saves/" + slot`); take the prefix off again
before `TryGetName`.

### How long a name can be

| Characters                                             | Take in the slot | Names that always fit |
|--------------------------------------------------------|------------------|-----------------------|
| `a-z`, `0-9`, `-`                                      | 1                | 128                   |
| `A-Z` and the space                                    | 2                | 64                    |
| Other punctuation, accented Latin, Greek, Cyrillic     | 4                | 32                    |
| Hebrew, Arabic, Thai, Japanese, Chinese                | 5                | 25                    |
| Most Korean syllables, emoji                           | 6                | 21                    |

### The encoding

It is part of the save format, so it doesn't change between versions.

| In the name                       | In the slot                                                                  | Example               |
|-----------------------------------|------------------------------------------------------------------------------|-----------------------|
| `a-z`, `0-9`, `-`                 | itself                                                                       | `hero-1` → `hero-1`   |
| `A-Z`                             | `_` and the lower-case letter                                                | `Hero` → `_hero`      |
| space                             | `__`                                                                         | `my run` → `my__run`  |
| anything else, `_` included       | `_`, a digit `n` (2 to 4), the Unicode code point as `n` base-36 digits      | `ї` → `_2uv`          |
| a reserved result                 | its first character written as a code point too                               | `con` → `_22ron`      |

## Slot names you write yourself

`SlotName` is optional. A slot name can be any string the layout and the storage accept:

| Where                                                                | Rules                                                                                                                   |
|----------------------------------------------------------------------|-------------------------------------------------------------------------------------------------------------------------|
| Every layout                                                         | Not null or empty. `/` nests. The last segment after a `/` can't be a [version or metadata name](SlotVersions.md#version-names). |
| [`MultiFileSaveLayout`](MultiFileSaveLayout.md)                      | Nor can it look like a shard file: 32 hex characters, optionally followed by `-` and 8 more.                            |
| [`FileStorage`](FileStorage.md#keys)                                 | No `\`, nothing that leaves the root folder.                                                                            |
| `FileStorage` on Windows                                             | None of `< > : " \| ? *`, not a device name (`con`, `prn`, `aux`, `nul`, `com0`-`com9`, `lpt0`-`lpt9`). The package doesn't check these. |
| `FileStorage`, letter case                                           | `Slot1` and `slot1` are one file on Windows and usually macOS, two on Linux and Android.                                |
| [`CloudSaveStorage`](CloudSaveStorage.md)                            | Keys up to 255 characters, without the reserved character (`.` by default).                                             |

Lower-case letters, digits, `-` and `_` are safe with all of them.
