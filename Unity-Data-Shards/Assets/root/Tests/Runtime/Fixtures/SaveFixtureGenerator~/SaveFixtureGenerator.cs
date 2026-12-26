using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace Saesentsessis.Persistence.Tests.Fixtures.Generator
{
	/// <summary>
	/// Turns the raw save fixtures into test data. For every
	/// <c>[assembly: SaveFixtureRelease("x.y.z")]</c> in the test assembly it reads
	/// <c>Fixtures~/x.y.z/&lt;config&gt;/&lt;key&gt;.bin</c> (next to the file declaring the attribute) and emits
	/// the partial class <c>SaveFixtureData</c>: the release and configuration names once each, one
	/// <c>SaveFixtureEntry</c> per file (indices, key, offset, length), and one byte block per release.
	/// </summary>
	/// <remarks>
	/// Each block is a <c>ReadOnlySpan&lt;byte&gt;</c> property over a constant array, which the compiler
	/// stores in the assembly image: reading it allocates nothing. A declared release without files is a
	/// compile error, so missing fixtures can't turn into zero tests. Reads the files from disk on every
	/// compilation: they're a few kilobytes per release.
	/// </remarks>
	[Generator(LanguageNames.CSharp)]
	public sealed class SaveFixtureGenerator : IIncrementalGenerator
	{
		private const string AttributeName = "Saesentsessis.Persistence.Tests.Fixtures.SaveFixtureReleaseAttribute";
		private const string FolderName = "Fixtures~";
		private const string FileExtension = ".bin";

		private static readonly DiagnosticDescriptor MissingFolder = new(
			"SFG001", "Save fixture folder missing",
			"No fixture folder for release {0}: expected {1}", "SaveFixtures", DiagnosticSeverity.Error, true);

		private static readonly DiagnosticDescriptor EmptyFolder = new(
			"SFG002", "Save fixture folder empty",
			"The fixture folder for release {0} holds no {1} files: {2}", "SaveFixtures", DiagnosticSeverity.Error, true);

		private static readonly DiagnosticDescriptor FileOutsideConfig = new(
			"SFG004", "Save fixture file outside a configuration folder",
			"Save fixture release '{0}': '{1}' lies directly in the release folder; fixtures go in <release>/<configuration>/<key>.bin",
			"SaveFixtures", DiagnosticSeverity.Error, true);

		private static readonly DiagnosticDescriptor DuplicateRelease = new(
			"SFG003", "Save fixture release declared twice",
			"Release {0} is declared more than once", "SaveFixtures", DiagnosticSeverity.Error, true);

		public void Initialize(IncrementalGeneratorInitializationContext context)
		{
			var releases = context.CompilationProvider.Select(static (compilation, _) => Collect(compilation));
			context.RegisterSourceOutput(releases, static (output, model) => Emit(output, model));
		}

		private sealed class Release
		{
			public Release(string version, string folder, Location location)
			{
				Version = version;
				Folder = folder;
				Location = location;
			}

			public string Version { get; }
			public string Folder { get; }
			public Location Location { get; }
		}

		private sealed class Model
		{
			public Model(bool hasAttribute, ImmutableArray<Release> releases)
			{
				HasAttribute = hasAttribute;
				Releases = releases;
			}

			public bool HasAttribute { get; }
			public ImmutableArray<Release> Releases { get; }
		}

		private static Model Collect(Compilation compilation)
		{
			// Only the assembly that declares the attribute type gets the data class.
			if (compilation.GetTypeByMetadataName(AttributeName) is not { } attributeType
				|| SymbolEqualityComparer.Default.Equals(attributeType.ContainingAssembly, compilation.Assembly) == false)
				return new Model(false, ImmutableArray<Release>.Empty);

			var releases = ImmutableArray.CreateBuilder<Release>();

			foreach (var attribute in compilation.Assembly.GetAttributes())
			{
				if (SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, attributeType) == false)
					continue;

				if (attribute.ConstructorArguments.Length != 1 || attribute.ConstructorArguments[0].Value is not string version)
					continue;

				var syntax = attribute.ApplicationSyntaxReference;
				var location = syntax?.GetSyntax().GetLocation() ?? Location.None;
				var declaringFile = syntax?.SyntaxTree.FilePath ?? string.Empty;

				// Unity passes absolute paths for packages outside the project and project-relative
				// ones for code under Assets; the compiler runs in the project folder.
				var directory = Path.GetDirectoryName(Path.GetFullPath(declaringFile)) ?? string.Empty;
				releases.Add(new Release(version, Path.Combine(directory, FolderName, version), location));
			}

			return new Model(true, releases.ToImmutable());
		}

		private sealed class ReleaseData
		{
			public ReleaseData(string version)
			{
				Version = version;
			}

			public string Version { get; }
			public List<(string Config, string Key, int Offset, int Length)> Entries { get; } = new();
			public List<byte> Bytes { get; } = new();
		}

		private static void Emit(SourceProductionContext output, Model model)
		{
			if (model.HasAttribute == false)
				return;

			var releases = new List<ReleaseData>();
			var seen = new HashSet<string>(StringComparer.Ordinal);

			foreach (var release in model.Releases.OrderBy(r => r.Version, StringComparer.Ordinal))
			{
				if (seen.Add(release.Version) == false)
				{
					output.ReportDiagnostic(Diagnostic.Create(DuplicateRelease, release.Location, release.Version));
					continue;
				}

				if (Directory.Exists(release.Folder) == false)
				{
					output.ReportDiagnostic(Diagnostic.Create(MissingFolder, release.Location, release.Version, release.Folder));
					continue;
				}

				var files = Directory.GetFiles(release.Folder, "*" + FileExtension, SearchOption.AllDirectories)
					.OrderBy(f => f, StringComparer.Ordinal)
					.ToArray();

				if (files.Length == 0)
				{
					output.ReportDiagnostic(Diagnostic.Create(EmptyFolder, release.Location, release.Version, FileExtension, release.Folder));
					continue;
				}

				var data = new ReleaseData(release.Version);
				foreach (var file in files)
				{
					// <release folder>/<config>/<key>.bin, where the key may itself contain '/'.
					var relative = file.Substring(release.Folder.Length).TrimStart('\\', '/').Replace('\\', '/');
					var separator = relative.IndexOf('/');

					// A file with no configuration folder above it has no configuration to belong to.
					if (separator <= 0)
					{
						output.ReportDiagnostic(Diagnostic.Create(FileOutsideConfig, release.Location, release.Version, relative));
						continue;
					}

					var config = relative.Substring(0, separator);
					var key = relative.Substring(separator + 1, relative.Length - separator - 1 - FileExtension.Length);
					var bytes = File.ReadAllBytes(file);

					data.Entries.Add((config, key, data.Bytes.Count, bytes.Length));
					data.Bytes.AddRange(bytes);
				}

				releases.Add(data);
			}

			var configs = releases.SelectMany(r => r.Entries).Select(e => e.Config)
				.Distinct().OrderBy(c => c, StringComparer.Ordinal).ToList();

			var source = new StringBuilder();
			source.AppendLine("// <auto-generated/>");
			source.AppendLine("// Generated by SaveFixtureGenerator from the Fixtures~ folder. Do not edit.");
			source.AppendLine("using System;");
			source.AppendLine();
			source.AppendLine("namespace Saesentsessis.Persistence.Tests.Fixtures");
			source.AppendLine("{");
			source.AppendLine("\tinternal static partial class SaveFixtureData");
			source.AppendLine("\t{");

			source.Append("\t\tinternal static readonly string[] Releases = { ")
				.Append(string.Join(", ", releases.Select(r => Literal(r.Version)))).AppendLine(" };");
			source.Append("\t\tinternal static readonly string[] Configs = { ")
				.Append(string.Join(", ", configs.Select(Literal))).AppendLine(" };");
			source.AppendLine();

			source.AppendLine("\t\t/// <summary>(release index, config index, key, offset in the release's block, length)</summary>");
			source.AppendLine("\t\tinternal static readonly SaveFixtureEntry[] Entries =");
			source.AppendLine("\t\t{");
			for (var r = 0; r < releases.Count; r++)
			{
				foreach (var entry in releases[r].Entries)
				{
					source.Append("\t\t\tnew SaveFixtureEntry(").Append(r).Append(", ")
						.Append(configs.IndexOf(entry.Config)).Append(", ")
						.Append(Literal(entry.Key)).Append(", ")
						.Append(entry.Offset).Append(", ")
						.Append(entry.Length).AppendLine("),");
				}
			}
			source.AppendLine("\t\t};");
			source.AppendLine();

			source.AppendLine("\t\t/// <summary>The byte block of release <paramref name=\"release\"/>, from the assembly image.</summary>");
			source.AppendLine("\t\tinternal static ReadOnlySpan<byte> Block(int release)");
			source.AppendLine("\t\t{");
			source.AppendLine("\t\t\tswitch (release)");
			source.AppendLine("\t\t\t{");
			for (var r = 0; r < releases.Count; r++)
				source.Append("\t\t\t\tcase ").Append(r).Append(": return Block").Append(r).AppendLine(";");
			source.AppendLine("\t\t\t\tdefault: throw new ArgumentOutOfRangeException(nameof(release));");
			source.AppendLine("\t\t\t}");
			source.AppendLine("\t\t}");

			for (var r = 0; r < releases.Count; r++)
			{
				var bytes = releases[r].Bytes;
				source.AppendLine();
				source.Append("\t\t// ").Append(releases[r].Version).Append(": ").Append(bytes.Count).AppendLine(" bytes");
				source.Append("\t\tprivate static ReadOnlySpan<byte> Block").Append(r).AppendLine(" => new byte[]");
				source.AppendLine("\t\t{");
				for (var i = 0; i < bytes.Count; i += 32)
				{
					source.Append("\t\t\t");
					var end = Math.Min(i + 32, bytes.Count);
					for (var j = i; j < end; j++)
						source.Append(bytes[j]).Append(',');

					source.AppendLine();
				}
				source.AppendLine("\t\t};");
			}

			source.AppendLine("\t}");
			source.AppendLine("}");

			output.AddSource("SaveFixtureData.g.cs", SourceText.From(source.ToString(), Encoding.UTF8));
		}

		private static string Literal(string value)
		{
			var builder = new StringBuilder(value.Length + 2).Append('"');
			foreach (var c in value)
			{
				if (c == '"' || c == '\\')
					builder.Append('\\');

				builder.Append(c);
			}

			return builder.Append('"').ToString();
		}
	}
}
