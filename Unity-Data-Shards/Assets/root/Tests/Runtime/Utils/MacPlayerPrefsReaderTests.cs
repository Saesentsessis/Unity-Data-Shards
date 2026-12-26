#if UNITY_EDITOR_OSX || UNITY_STANDALONE_OSX
using NUnit.Framework;
using Saesentsessis.Persistence.Utils;
using UnityEngine;

namespace Saesentsessis.Persistence.Tests
{
	/// <summary>The macOS reader against the real preferences of the user.</summary>
	/// <remarks>
	/// Only a Mac can tell whether the domain that the reader asks for is the one Unity writes, and whether a change is
	/// visible at once: the file of the preferences is several seconds behind.
	/// </remarks>
	public class MacPlayerPrefsReaderTests
	{
		private const string Postfix = ".udsreadertest";

		[Test]
		public void EnumeratesAKeyItJustWrote()
		{
			PlayerPrefsRoundTrip.Run(new MacPlayerPrefsReader(), Postfix);
		}

		[Test]
		public void EnumerateKeys_AfterEveryChange_IsUpToDate()
		{
			using var reader = new MacPlayerPrefsReader();
			string longName = new('x', 300);
			string[] names = { "uds-first", "uds-Збереження", longName };

			try
			{
				for (int i = 0; i < names.Length; i++)
				{
					PlayerPrefs.SetString(names[i] + Postfix, "eA==");
					PlayerPrefs.Save();
					CollectionAssert.AreEquivalent(names[..(i + 1)], reader.EnumerateKeys(Postfix).ToArray());
				}

				PlayerPrefs.DeleteKey(names[0] + Postfix);
				PlayerPrefs.Save();
				CollectionAssert.AreEquivalent(names[1..], reader.EnumerateKeys(Postfix).ToArray());
			}
			finally
			{
				foreach (string name in names)
					PlayerPrefs.DeleteKey(name + Postfix);

				PlayerPrefs.Save();
			}

			Assert.AreEqual(0, reader.EnumerateKeys(Postfix).Length);
		}

		[Test]
		public void IsTheReaderThisPlatformResolvesTo()
		{
			Assert.IsInstanceOf<MacPlayerPrefsReader>(PlayerPrefsUtils.Shared);
		}
	}
}
#endif
