using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using NUnit.Framework;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Layout;
using Saesentsessis.Persistence.Serialization;
using Saesentsessis.Persistence.Storage;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine.TestTools;
using Kind = Saesentsessis.Persistence.Tests.FaultInjectingStorage.OperationKind;
#if PERSISTENCE_HAS_UNITASK
using StringTask = Cysharp.Threading.Tasks.UniTask<string>;
using TaskType = Cysharp.Threading.Tasks.UniTask;
#else
using StringTask = System.Threading.Tasks.Task<string>;
using TaskType = System.Threading.Tasks.Task;
#endif

namespace Saesentsessis.Persistence.Tests
{
	/// <summary>
	/// A save's optional metadata file (<see cref="SaveOptions.Metadata"/>, <see cref="ISlotMetadataLayout"/>):
	/// written beside the save, read without it, checked against the envelope's reference, carried by
	/// versions, deleted with its slot.
	/// </summary>
	public class SlotMetadataTests
	{
		private const string Slot = "hero";
		private const string Old = SlotVersionNames.Previous;
		private const string None = "(none)";

		private static readonly Guid A = new("3e7a0000-0000-4000-8000-00000000000a");

		private static readonly string Manual = SlotVersionNames.Backup("manual", new DateTime(2026, 9, 28, 21, 56, 21, DateTimeKind.Utc));

		private string _directory;

		public static IEnumerable<string> Layouts() => new[] { "single-file", "multi-file" };

		public static IEnumerable<string> Storages() => new[] { "memory", "movable", "file" };

		[SetUp]
		public void SetUp() => _directory = Path.Combine(Path.GetTempPath(), "uds-meta-" + Guid.NewGuid().ToString("N"));

		[TearDown]
		public void TearDown()
		{
			if (Directory.Exists(_directory))
				Directory.Delete(_directory, true);
		}

		[Test]
		public void Header_Is64Bytes_AndV4HeadersStillRead()
		{
			Assert.AreEqual(64, UnsafeUtility.SizeOf<SaveEnvelopeHeader>());

			// A v4 header: the first 32 bytes, followed directly by its (empty) type table.
			var bytes = new byte[32];
			BitConverter.GetBytes(4).CopyTo(bytes, 8);
			BitConverter.GetBytes(SaveEnvelopeHeader.ExpectedMagic).CopyTo(bytes, 12);

			var consumed = ((ReadOnlySpan<byte>)bytes).ParseEnvelopeHeader(out var header);

			Assert.AreEqual(32, consumed);
			Assert.AreEqual(4, header.FormatVersion);
			Assert.AreEqual(0, header.MetadataLength, "the fields v4 lacks read as zero");
		}

		[UnityTest]
		public IEnumerator Metadata_IsStoredBesideTheSave_AndChecked([ValueSource(nameof(Layouts))] string layout,
			[ValueSource(nameof(Storages))] string storageKind) => AsyncTest.Run(async () =>
		{
			var storage = CreateStorage(storageKind);
			var saveLayout = CreateLayout(layout, storage);
			using var manager = new SaveManager(new UnityJsonSerializer(), saveLayout);

			await manager.SaveAsync(Slot, Shards(1), new SaveOptions(Bytes("chapter 1")));

			Assert.AreEqual("chapter 1 Matches", await DescribeAsync(manager, null));

			// What a load screen does: list, then read the small file only.
			var slots = new List<SaveSlotInfo>();
			var browser = new SaveSlotBrowser(storage, (ISlotKeyMapper)saveLayout);
			await browser.PopulateAsync(slots);
			Assert.AreEqual(1, slots.Count);
			Assert.IsTrue(slots[0].HasMetadata);
			Assert.Greater(slots[0].MetadataBytes, 0);

			using (var read = await browser.ReadMetadataAsync(Slot))
			{
				Assert.AreEqual(SlotMetadataState.Unverified, read.State);
				Assert.AreEqual("chapter 1", Text(read));
			}

			var header = await browser.ReadHeaderAsync(Slot);
			Assert.AreEqual(Encoding.UTF8.GetByteCount("chapter 1"), header.MetadataLength);

			Assert.AreEqual("a=1", Describe(await manager.LoadAsync(Slot)), "the save itself is unaffected");
		});

		[UnityTest]
		public IEnumerator ASaveWithoutMetadata_DeletesTheFileAnEarlierSaveLeft([ValueSource(nameof(Layouts))] string layout,
			[ValueSource(nameof(Storages))] string storageKind) => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(layout, CreateStorage(storageKind));

			await manager.SaveAsync(Slot, Shards(1), new SaveOptions(Bytes("chapter 1")));
			await manager.SaveAsync(Slot, Shards(2));

			Assert.AreEqual(None, await DescribeAsync(manager, null));
		});

		[UnityTest]
		public IEnumerator Versions_CarryTheirOwnMetadata([ValueSource(nameof(Layouts))] string layout,
			[ValueSource(nameof(Storages))] string storageKind) => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager(layout, CreateStorage(storageKind));

			await manager.SaveAsync(Slot, Shards(1), new SaveOptions(Bytes("one")));
			await manager.SaveAsync(Slot, Shards(2), new SaveOptions(Bytes("two"), Old));
			Assert.AreEqual("one Matches", await DescribeAsync(manager, Old), "the kept save took its file along");
			Assert.AreEqual("two Matches", await DescribeAsync(manager, null));

			Assert.IsTrue(await manager.CopyToVersionAsync(Slot, Manual));
			Assert.AreEqual("two Matches", await DescribeAsync(manager, Manual));

			// A keeping save without metadata: old gets the previous save's file, the live save has none.
			await manager.SaveAsync(Slot, Shards(3), new SaveOptions(keepPreviousAs: Old));
			Assert.AreEqual("two Matches", await DescribeAsync(manager, Old));
			Assert.AreEqual(None, await DescribeAsync(manager, null));

			// And the next one keeps that save, which had none: old's file is cleared, not left behind.
			await manager.SaveAsync(Slot, Shards(4), new SaveOptions(Bytes("four"), Old));
			Assert.AreEqual(None, await DescribeAsync(manager, Old));

			Assert.IsTrue(await manager.RenameVersionAsync(Slot, Manual, Old));
			Assert.AreEqual("two Matches", await DescribeAsync(manager, Old));
			Assert.AreEqual(None, await DescribeAsync(manager, Manual));

			// A swap: the version's file and the live save's change places with them.
			await manager.RestoreVersionAsync(Slot, Old, Old);
			Assert.AreEqual("two Matches", await DescribeAsync(manager, null));
			Assert.AreEqual("four Matches", await DescribeAsync(manager, Old));

			await manager.RestoreVersionAsync(Slot, Old);
			Assert.AreEqual("four Matches", await DescribeAsync(manager, null));

			await manager.DeleteVersionAsync(Slot, Old);
			Assert.AreEqual(None, await DescribeAsync(manager, Old));
		});

		[UnityTest]
		public IEnumerator DeletingASlot_DeletesEveryMetadataFile([ValueSource(nameof(Layouts))] string layout)
			=> AsyncTest.Run(async () =>
		{
			var memory = new MemoryStorage();
			using var manager = CreateManager(layout, memory);

			await manager.SaveAsync(Slot, Shards(1), new SaveOptions(Bytes("one")));
			await manager.SaveAsync(Slot, Shards(2), new SaveOptions(Bytes("two"), Old));
			await manager.CopyToVersionAsync(Slot, Manual);

			await manager.DeleteAsync(Slot);

			Assert.AreEqual(0, memory.Data.Count, string.Join(", ", memory.Data.Keys));
		});

		[UnityTest]
		public IEnumerator AMetadataWriteThatFails_DoesNotFailTheSave_AndLeavesAFileShownAsStale([ValueSource(nameof(Layouts))] string layout)
			=> AsyncTest.Run(async () =>
		{
			var storage = new FaultInjectingStorage(new MemoryStorage());
			using var manager = CreateManager(layout, storage);

			await manager.SaveAsync(Slot, Shards(1), new SaveOptions(Bytes("one")));

			// The save commits; the metadata file's write after it fails.
			storage.FailWhen((kind, key) => kind == Kind.Write && key == SlotVersionNames.MetadataKey(Slot));
			LogAssert.Expect(UnityEngine.LogType.Warning, new System.Text.RegularExpressions.Regex("metadata file couldn't be updated"));

			var shards = Shards(2);
			var result = await manager.SaveAsync(Slot, shards, new SaveOptions(Bytes("two"), Old));

			Assert.IsFalse(result.MetadataSaved, "reported, not thrown: the save is on storage");
			Assert.IsTrue(result.KeptPrevious, "and what the save did is still reported");
			Assert.IsFalse(shards[0].IsDirty, "the save's bookkeeping ran: its shards are clean");

			storage.Recover();

			Assert.AreEqual("a=2", Describe(await manager.LoadAsync(Slot)), "the save itself was committed");
			Assert.AreEqual("(missing, Stale)", await DescribeAsync(manager, null), "the save references a file that wasn't written");
			Assert.AreEqual("one Matches", await DescribeAsync(manager, Old), "the kept save took its file along before the failure");

			await manager.SaveAsync(Slot, Shards(3), new SaveOptions(Bytes("three")));
			Assert.AreEqual("three Matches", await DescribeAsync(manager, null), "the next save repairs it");
		});

		[UnityTest]
		public IEnumerator MetadataNames_AreReservedSlotNames() => AsyncTest.Run(async () =>
		{
			using var manager = CreateManager("single-file", new MemoryStorage());

			Assert.Throws<ArgumentException>(() => manager.SaveAsync("chapter/meta", Shards(1)));
			Assert.Throws<ArgumentException>(() => manager.SaveAsync("chapter/META", Shards(1)));
			Assert.Throws<ArgumentException>(() => manager.SaveAsync("chapter/meta_old", Shards(1)));
			Assert.Throws<ArgumentException>(() => manager.SaveAsync("chapter/meta_backup_auto-20260101-000000", Shards(1)));

			// Only exactly these shapes: other names stay free.
			await manager.SaveAsync("chapter/metadata", Shards(1));
			await manager.SaveAsync("chapter/meta_x", Shards(1));
			await manager.SaveAsync("meta", Shards(1));
		});

		[Test]
		public void LayoutsWithoutMetadata_SayItIsNotSupported()
		{
			using var manager = new SaveManager(new UnityJsonSerializer(), new CapturingLayout());

			Assert.IsFalse(manager.SupportsMetadata);
			Assert.Throws<NotSupportedException>(() => manager.SaveAsync(Slot, Shards(1), new SaveOptions(Bytes("x"))));
			Assert.Throws<NotSupportedException>(() => manager.ReadMetadataAsync(Slot));
		}

		#region Helpers

		private IStorage CreateStorage(string kind) => kind switch
		{
			"memory" => new MemoryStorage(),
			"movable" => new MovableFaultInjectingStorage(new MemoryStorage()),
			_ => new FileStorage(_directory),
		};

		private static SaveManager CreateManager(string layout, IStorage storage)
			=> new(new UnityJsonSerializer(), CreateLayout(layout, storage));

		private static ISaveLayout CreateLayout(string layout, IStorage storage)
			=> layout == "multi-file" ? new MultiFileSaveLayout(storage) : new SingleFileSaveLayout(storage);

		private static List<IDataShard> Shards(int value) => new() { new TestShard(A, value) };

		private static ReadOnlyMemory<byte> Bytes(string text) => Encoding.UTF8.GetBytes(text);

		private static string Text(SlotMetadata metadata) => Encoding.UTF8.GetString(metadata.Data.ToArray());

		private static string Describe(IEnumerable<IDataShard> shards)
			=> string.Join(" ", shards.Cast<TestShard>().Select(s => $"a={s.value}"));

		private static async StringTask DescribeAsync(SaveManager manager, string version)
		{
			using var metadata = await manager.ReadMetadataAsync(Slot, version);

			if (metadata.Found == false)
				return metadata.State == SlotMetadataState.None ? None : $"(missing, {metadata.State})";

			return $"{Text(metadata)} {metadata.State}";
		}

		#endregion
	}
}
