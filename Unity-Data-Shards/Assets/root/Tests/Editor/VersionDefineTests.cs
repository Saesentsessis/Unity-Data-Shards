using System.IO;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEditor;

namespace Saesentsessis.Persistence.Editor.Tests
{
	/// <summary>
	/// Version gates on optional packages. A gate set too low turns an incompatible install into a compile
	/// error in the user's project instead of a quietly absent integration.
	/// </summary>
	public class VersionDefineTests
	{
		[TestCase("Saesentsessis.Persistence.CloudSave")]
		[TestCase("Saesentsessis.Persistence.Runtime")]
		public void CloudSaveGate_RequiresTheVersionWithPlayerFiles(string assembly)
		{
			// CloudSaveStorage calls CloudSaveService.Instance.Files.Player (SaveAsync with a Stream among
			// others), which Cloud Save 3.0.0 introduced; with 2.x installed it would not compile.
			var text = File.ReadAllText(FindAsmdef(assembly));
			var gate = Regex.Match(text, @"""name""\s*:\s*""com\.unity\.services\.cloudsave""\s*,\s*""expression""\s*:\s*""([^""]*)""");

			Assert.IsTrue(gate.Success, $"{assembly} no longer gates on com.unity.services.cloudsave.");
			Assert.AreEqual("3.0.0", gate.Groups[1].Value);
		}

		private static string FindAsmdef(string assembly)
		{
			foreach (var guid in AssetDatabase.FindAssets($"{assembly} t:AssemblyDefinitionAsset"))
			{
				var path = AssetDatabase.GUIDToAssetPath(guid);

				if (Path.GetFileNameWithoutExtension(path) == assembly)
					return Path.GetFullPath(path);
			}

			Assert.Fail($"No assembly definition named {assembly}.");
			return null;
		}
	}
}
