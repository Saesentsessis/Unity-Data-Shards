# System.Text.Json Serializer

An `ISerializer` for Unity Data Shards backed by **System.Text.Json**, with a zero-allocation
`SerializableGuid` ⇄ hex-string converter.

## Prerequisite

System.Text.Json is not bundled with Unity. Install it as an auto-referenced managed plugin, e.g.
via [NuGetForUnity](https://github.com/GlitchEnzo/NuGetForUnity):

```
NuGet → Manage NuGet Packages → search "System.Text.Json" → Install
```

Ensure the imported `System.Text.Json.dll` (and its dependencies) is marked **Auto Referenced** in
its plugin importer so this sample's assembly can see it.

## Usage

```csharp
using Saesentsessis.Persistence;
using Saesentsessis.Persistence.Layout;
using Saesentsessis.Persistence.Serialization.SystemTextJson;
using Saesentsessis.Persistence.Storage;

var serializer = new SystemTextJsonSerializer();
var manager = new SaveManager(serializer, new SingleFileSaveLayout(new FileStorage()));
```

Pass a configured `JsonSerializerOptions` to the constructor for custom naming policies,
converters, etc. Your options **replace** the defaults entirely: nothing is added to them, so
include the `SerializableGuid` converter and the private-field modifier below yourself.

## Shard field visibility

With the default options this serializer follows Unity's rules, like `UnityJsonSerializer`: it
enables `IncludeFields` for public fields and adds a resolver modifier that also serializes
private `[SerializeField]` fields, so a private `id` behind a get-only `Identifier` round-trips.

Options you pass yourself need the same two pieces, or private `[SerializeField]` state is
silently dropped (System.Text.Json 8+):

```csharp
var options = new JsonSerializerOptions
{
    IncludeFields = true,
    Converters = { new SerializableGuidJsonConverter() },
    TypeInfoResolver = new DefaultJsonTypeInfoResolver
    {
        Modifiers =
        {
            info =>
            {
                // Converter-owned types and primitives have no property list.
                if (info.Kind != JsonTypeInfoKind.Object)
                    return;

                foreach (var f in info.Type.GetFields(BindingFlags.NonPublic | BindingFlags.Instance))
                    if (f.IsDefined(typeof(UnityEngine.SerializeField), false))
                    {
                        var prop = info.CreateJsonPropertyInfo(f.FieldType, f.Name);
                        prop.Get = f.GetValue;
                        prop.Set = f.SetValue;
                        info.Properties.Add(prop);
                    }
            }
        }
    }
};
var serializer = new SystemTextJsonSerializer(options);
```

## IL2CPP note

This serializer uses reflection (Unity cannot run the System.Text.Json source generator). On IL2CPP
builds, preserve your shard types and their members from managed stripping with a `link.xml` or
`[Preserve]` attributes, or serialization will fail at runtime.
