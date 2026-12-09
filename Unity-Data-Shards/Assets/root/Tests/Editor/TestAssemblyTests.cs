using System.IO;
using NUnit.Framework;
using UnityEditor;

namespace Saesentsessis.Persistence.Editor.Tests
{
	/// <summary>
	/// The package's test assemblies must compile only where tests are wanted. Without the
	/// UNITY_INCLUDE_TESTS constraint Unity compiles them in every project that installs the package,
	/// and a project without the Test Framework then fails to compile ("NUnit could not be found").
	/// </summary>
	public class TestAssemblyTests
	{
		[TestCase("Saesentsessis.Persistence.Tests")]
		[TestCase("Saesentsessis.Persistence.Editor.Tests")]
		public void TestAssembly_CompilesOnlyWhenTestsAreIncluded(string assembly)
		{
			string path = null;

			foreach (var guid in AssetDatabase.FindAssets($"{assembly} t:AssemblyDefinitionAsset"))
			{
				var candidate = AssetDatabase.GUIDToAssetPath(guid);

				if (Path.GetFileNameWithoutExtension(candidate) == assembly)
					path = candidate;
			}

			Assert.IsNotNull(path, $"No assembly definition named {assembly}.");

			var definition = File.ReadAllText(Path.GetFullPath(path));
			var constraints = definition.Substring(definition.IndexOf("\"defineConstraints\""));
			constraints = constraints.Substring(0, constraints.IndexOf(']'));

			StringAssert.Contains("\"UNITY_INCLUDE_TESTS\"", constraints);
		}
	}
}
