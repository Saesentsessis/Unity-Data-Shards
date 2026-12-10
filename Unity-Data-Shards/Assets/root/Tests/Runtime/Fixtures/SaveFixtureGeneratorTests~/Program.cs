using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Saesentsessis.Persistence.Tests.Fixtures.Generator;

// Each check builds a fixture folder in a temporary directory, compiles a release declaration next to
// it and runs the generator the way Unity's compiler does.
var failures = 0;

Check("a well-formed release generates its data class without diagnostics", () =>
{
	var result = Run(("config/slot.bin", new byte[] { 1, 2, 3 }));
	return result.Exception == null && result.Diagnostics.IsEmpty && result.GeneratedSources.Length == 1;
});

Check("a .bin directly in the release folder reports SFG004 instead of crashing the generator", () =>
{
	var result = Run(("config/slot.bin", new byte[] { 1 }), ("stray.bin", new byte[] { 2 }));
	return result.Exception == null && result.Diagnostics.Any(d => d.Id == "SFG004");
});

Console.WriteLine(failures == 0 ? "All checks passed." : $"{failures} check(s) failed.");
return failures == 0 ? 0 : 1;

void Check(string name, Func<bool> check)
{
	bool passed;

	try
	{
		passed = check();
	}
	catch (Exception exception)
	{
		Console.WriteLine($"  {exception}");
		passed = false;
	}

	Console.WriteLine($"{(passed ? "PASS" : "FAIL")} {name}");

	if (passed == false)
		failures++;
}

static GeneratorRunResult Run(params (string Path, byte[] Bytes)[] files)
{
	var root = Path.Combine(Path.GetTempPath(), "sfg-" + Guid.NewGuid().ToString("N"));
	var release = Path.Combine(root, "Fixtures~", "9.9.9");

	try
	{
		foreach (var (path, bytes) in files)
		{
			var full = Path.Combine(release, path);
			Directory.CreateDirectory(Path.GetDirectoryName(full)!);
			File.WriteAllBytes(full, bytes);
		}

		const string attribute =
			"namespace Saesentsessis.Persistence.Tests.Fixtures {\n" +
			"  [System.AttributeUsage(System.AttributeTargets.Assembly, AllowMultiple = true)]\n" +
			"  public sealed class SaveFixtureReleaseAttribute : System.Attribute { public SaveFixtureReleaseAttribute(string version) { } }\n" +
			"}";
		const string declaration = "[assembly: Saesentsessis.Persistence.Tests.Fixtures.SaveFixtureRelease(\"9.9.9\")]";

		var trees = new List<SyntaxTree>
		{
			CSharpSyntaxTree.ParseText(attribute, path: Path.Combine(root, "SaveFixtureReleaseAttribute.cs")),
			CSharpSyntaxTree.ParseText(declaration, path: Path.Combine(root, "SaveFixtureReleases.cs")),
		};

		var compilation = CSharpCompilation.Create("Saesentsessis.Persistence.Tests", trees,
			new[] { MetadataReference.CreateFromFile(typeof(object).Assembly.Location) },
			new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

		GeneratorDriver driver = CSharpGeneratorDriver.Create(new SaveFixtureGenerator());
		driver = driver.RunGenerators(compilation);
		return driver.GetRunResult().Results.Single();
	}
	finally
	{
		if (Directory.Exists(root))
			Directory.Delete(root, true);
	}
}
