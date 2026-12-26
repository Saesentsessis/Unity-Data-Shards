using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Layout;
using Saesentsessis.Persistence.Serialization;
using Saesentsessis.Persistence.Storage;
using UnityEngine.TestTools;

namespace Saesentsessis.Persistence.Tests
{
	/// <summary>
	/// <see cref="SlotName"/>: every accepted name gets a slot of its own that all storages and layouts take, and the
	/// slot gives the name back.
	/// </summary>
	public class SlotNameTests
	{
		private static readonly string[] Names =
		{
			"hero", "My Save 1", "MY SAVE 1", "my_save_1", "a/b\\c", "..", ".", "C:\\x", "what?*<>|\"", "100%",
			"-", "한국어 저장",
			"Збереження Їжака", "Ärger", "セーブ", "🧙 wizard", "é", "e\u0301", "a__b", "_a", "_22p", "!", "~",
			"con", "CON", "nul", "com1", "lpt9", "com", "com10", "console", "old", "Old", "meta", "metaOld",
			"backupManual-20261226-120000", "backup_manual-20261226-120000", "metaBackupAuto-20261226-120000",
			"0123456789abcdef0123456789abcdef", "0123456789abcdef0123456789abcdef-00000001",
		};

		[TestCase("hero-1", "hero-1")]
		[TestCase("My Save", "_my___save")]
		[TestCase("a_b", "a_22nb")]
		[TestCase("ї", "_2uv")]
		[TestCase("セ", "_39mj")]
		[TestCase("🧙", "_42rx5")]
		[TestCase("con", "_22ron")]
		[TestCase("old", "_233ld")]
		public void TryCreate_KnownName_KeepsItsSlot(string name, string expected)
		{
			// Saves are found by these: a change to any of them loses players' saves.
			Assert.IsTrue(SlotName.TryCreate(name, out string slot));
			Assert.AreEqual(expected, slot);
		}

		[Test]
		public void TryCreate_EveryName_RoundTripsThroughASafeSlotOfItsOwn()
		{
			var slots = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

			foreach (string name in Names)
			{
				Assert.IsTrue(SlotName.TryCreate(name, out string slot, out SlotNameError error), $"{name}: {error}");
				StringAssert.IsMatch("^[a-z0-9_-]+$", slot);
				Assert.IsTrue(slots.TryAdd(slot, name), $"'{name}' shares '{slot}' with another name");

				Assert.IsTrue(SlotName.TryGetName(slot, out string back), slot);
				Assert.AreEqual(name, back);
			}
		}

		[Test]
		public void TryCreate_EveryName_IsAcceptedByTheLayoutsAlsoAfterAPrefix()
		{
			using var single = new SingleFileSaveLayout(new MemoryStorage());
			using var multi = new MultiFileSaveLayout(new MemoryStorage());

			foreach (string name in Names)
			{
				SlotName.TryCreate(name, out string slot);

				foreach (ISaveLayout layout in new ISaveLayout[] { single, multi })
				{
					Assert.DoesNotThrow(() => layout.ValidateSlot(slot), name);
					Assert.DoesNotThrow(() => layout.ValidateSlot("saves/" + slot), name);
				}
			}
		}

		[Test]
		public void TryCreate_RandomNames_RoundTrip()
		{
			var random = new Random(20261226);
			var slots = new Dictionary<string, string>();

			for (var i = 0; i < 20_000; i++)
			{
				string name = RandomName(random).Trim();

				if (name.Length == 0)
					continue;

				Assert.IsTrue(SlotName.TryCreate(name, out string slot, out SlotNameError error), $"{error}: {name}");
				Assert.IsTrue(SlotName.TryGetName(slot, out string back));
				Assert.AreEqual(name, back);

				if (slots.TryGetValue(slot, out string other))
					Assert.AreEqual(other, name, "two names share a slot");

				slots[slot] = name;
			}
		}

		[Test]
		public void TryCreate_WhiteSpaceAround_IsTrimmed()
		{
			Assert.IsTrue(SlotName.TryCreate("  hero\n", out string slot));
			Assert.AreEqual("hero", slot);
		}

		[TestCase(null, SlotNameError.Empty)]
		[TestCase("", SlotNameError.Empty)]
		[TestCase(" \t ", SlotNameError.Empty)]
		[TestCase("a\tb", SlotNameError.InvalidCharacter)]
		[TestCase("a\0b", SlotNameError.InvalidCharacter)]
		public void TryCreate_UnusableName_SaysWhy(string name, SlotNameError expected)
		{
			Assert.IsFalse(SlotName.TryCreate(name, out string slot, out SlotNameError error));
			Assert.AreEqual(expected, error);
			Assert.IsNull(slot);
		}

		[Test]
		public void TryCreate_HalfASurrogatePair_IsInvalid()
		{
			// From characters: neither an attribute nor, in an IL2CPP player, a string literal can carry half a pair,
			// and the compiler makes a literal of "a" + '\uD83E'.
			foreach (char[] characters in new[]
			{
				new[] { 'a', '\uD83E' },
				new[] { '\uDDD9', 'a' },
				new[] { '\uD83E', '\uD83E' },
			})
			{
				var name = new string(characters);
				Assert.IsFalse(SlotName.TryCreate(name, out _, out SlotNameError error));
				Assert.AreEqual(SlotNameError.InvalidCharacter, error);
			}
		}

		[Test]
		public void TryCreate_LengthLimits_Hold()
		{
			Assert.IsTrue(SlotName.TryCreate(new string('a', SlotName.MaxLength), out _));
			AssertTooLong(new string('a', SlotName.MaxLength + 1));

			// The longest encoding per char: four digits, for any character past U+B63F.
			Assert.IsTrue(SlotName.TryCreate(new string('\uFFFD', SlotName.SafeNameLength), out _));
			AssertTooLong(new string('\uFFFD', SlotName.SafeNameLength + 1));

			Assert.IsTrue(SlotName.TryCreate(new string('ї', 32), out _));
			AssertTooLong(new string('ї', 33));
		}

		[TestCase("")]
		[TestCase("Hero")]
		[TestCase("a b")]
		[TestCase("saves/hero")]
		[TestCase("a_")]
		[TestCase("_1a")]
		[TestCase("_5aaaaa")]
		[TestCase("_22")]
		[TestCase("_2-a")]
		[TestCase("_22p", Description = "a, the long way")]
		[TestCase("_22rat", Description = "cat, escaped without need")]
		[TestCase("con")]
		[TestCase("old")]
		[TestCase("__a", Description = "a leading space, which is trimmed")]
		[TestCase("_416o0", Description = "a surrogate")]
		[TestCase("_4zzzz", Description = "past U+10FFFF")]
		public void TryGetName_SlotNotMadeHere_IsRefused(string slot)
		{
			Assert.IsFalse(SlotName.TryGetName(slot, out string name), name);
			Assert.IsNull(name);
		}

		[Test]
		public void TryGetName_TooLongASlot_IsRefused()
			=> Assert.IsFalse(SlotName.TryGetName(new string('a', SlotName.MaxLength + 1), out _));

		[UnityTest]
		public IEnumerator Slots_OnTheFileSystem_SaveListAndLoad([Values(false, true)] bool multiFile)
			=> AsyncTest.Run(async () =>
		{
			string directory = Path.Combine(Path.GetTempPath(), "uds-names-" + Guid.NewGuid().ToString("N"));

			try
			{
				var storage = new FileStorage(directory);
				ISaveLayout layout = multiFile ? new MultiFileSaveLayout(storage) : new SingleFileSaveLayout(storage);
				using var manager = new SaveManager(new UnityJsonSerializer(), layout);

				for (var i = 0; i < Names.Length; i++)
				{
					SlotName.TryCreate(Names[i], out string slot);
					await manager.SaveAsync(slot, new List<IDataShard> { new TestShard(Guid.NewGuid(), i) });
				}

				var listed = new List<SaveSlotInfo>();
				await new SaveSlotBrowser(storage, (ISlotKeyMapper)layout).PopulateAsync(listed);
				Assert.AreEqual(Names.Length, listed.Count);

				foreach (SaveSlotInfo info in listed)
				{
					Assert.IsTrue(SlotName.TryGetName(info.Slot, out string name), info.Slot);
					IReadOnlyList<IDataShard> shards = await manager.LoadAsync(info.Slot);
					Assert.AreEqual(name, Names[((TestShard)shards[0]).value]);
				}
			}
			finally
			{
				Directory.Delete(directory, true);
			}
		});

		private static void AssertTooLong(string name)
		{
			Assert.IsFalse(SlotName.TryCreate(name, out _, out SlotNameError error));
			Assert.AreEqual(SlotNameError.TooLong, error);
		}

		/// <summary>Up to 20 characters, mostly from the ones the encoding itself uses.</summary>
		private static string RandomName(Random random)
		{
			var name = "";

			for (int count = random.Next(1, 21); count > 0; count--)
				name += random.Next(8) switch
				{
					0 => "_",
					1 => " ",
					2 => ((char)random.Next('A', 'Z' + 1)).ToString(),
					3 => ((char)random.Next('0', '9' + 1)).ToString(),
					4 => ((char)random.Next(0x21, 0x7F)).ToString(),
					5 => ((char)random.Next(0xA1, 0xD800)).ToString(),
					6 => name.Length < 14 ? char.ConvertFromUtf32(random.Next(0x10000, 0x110000)) : "a",
					_ => ((char)random.Next('a', 'z' + 1)).ToString(),
				};

			return name;
		}
	}
}
