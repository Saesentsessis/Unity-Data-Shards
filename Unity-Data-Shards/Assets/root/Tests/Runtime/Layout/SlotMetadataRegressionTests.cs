using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using NUnit.Framework;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Layout;
using Saesentsessis.Persistence.Serialization;
using UnityEngine;
using UnityEngine.TestTools;
using Kind = Saesentsessis.Persistence.Tests.FaultInjectingStorage.OperationKind;
#if PERSISTENCE_HAS_UNITASK
using StringTask = Cysharp.Threading.Tasks.UniTask<string>;
#else
using StringTask = System.Threading.Tasks.Task<string>;
#endif

namespace Saesentsessis.Persistence.Tests
{
	/// <summary>
	/// Regression tests for the audit of slot metadata files (2026-12-10, items g1 to g6). Each reproduces one
	/// finding's scenario.
	/// </summary>
	public class SlotMetadataRegressionTests
	{
		private const string Slot = "hero";
		private const string Old = SlotVersionNames.Previous;
		private const string None = "(none)";

		private static readonly Guid A = new("7a7e0000-0000-4000-8000-00000000000a");

		public static IEnumerable<string> Layouts() => new[] { "single-file", "multi-file" };

		#region g1. Nothing fails a committed save

		[UnityTest]
		public IEnumerator CancellingDuringTheMetadataStep_DoesNotFailTheSave([ValueSource(nameof(Layouts))] string layout)
			=> AsyncTest.Run(async () =>
		{
			var storage = new FaultInjectingStorage(new MemoryStorage());
			using var manager = CreateManager(layout, storage);
			using var cancellation = new CancellationTokenSource();

			// The caller cancels just as the metadata file's write starts, after the save's commit.
			storage.Delay(Kind.Write, 1);
			storage.FailWhen((kind, key) =>
			{
				if (kind == Kind.Write && key == SlotVersionNames.MetadataKey(Slot))
					cancellation.Cancel();

				return false;
			});

			var shards = Shards(1);
			var result = await manager.SaveAsync(Slot, shards, new SaveOptions(Bytes("one")), cancellation.Token);

			Assert.IsTrue(result.MetadataSaved);
			Assert.IsFalse(shards[0].IsDirty);
			Assert.AreEqual("one Matches", await DescribeAsync(manager, null));
		});

		#endregion

		#region g2. No storage operation for a game without metadata; delete once when unknown

		[UnityTest]
		public IEnumerator MultiFile_WithoutMetadata_TouchesNoMetadataFile() => AsyncTest.Run(async () =>
		{
			var storage = new FaultInjectingStorage(new MemoryStorage());
			using var manager = CreateManager("multi-file", storage);

			await manager.SaveAsync(Slot, Shards(1));

			for (var i = 2; i <= 5; i++)
				await manager.SaveAsync(Slot, Shards(i), new SaveOptions(keepPreviousAs: Old));

			await manager.SaveAsync(Slot, Shards(6));

			Assert.AreEqual(0, MetadataOperations(storage), storage.DescribeLog());
		});

		[UnityTest]
		public IEnumerator SingleFile_WithoutMetadata_DeletesEachUnknownFileOnce_ThenNothing() => AsyncTest.Run(async () =>
		{
			var storage = new FaultInjectingStorage(new MemoryStorage());
			using var manager = CreateManager("single-file", storage);

			// The live file and old's file aren't known yet: each is deleted once, then known to be absent.
			await manager.SaveAsync(Slot, Shards(1));
			await manager.SaveAsync(Slot, Shards(2), new SaveOptions(keepPreviousAs: Old));
			Assert.LessOrEqual(MetadataOperations(storage), 2, storage.DescribeLog());

			storage.Log.Clear();

			for (var i = 3; i <= 6; i++)
				await manager.SaveAsync(Slot, Shards(i), new SaveOptions(keepPreviousAs: Old));

			await manager.SaveAsync(Slot, Shards(7));

			Assert.AreEqual(0, MetadataOperations(storage), storage.DescribeLog());
		});

		[UnityTest]
		public IEnumerator AMetadataWriteThatLandsAndThenFails_IsDeletedByTheNextSaveWithout() => AsyncTest.Run(async () =>
		{
			var storage = new FaultInjectingStorage(new MemoryStorage());
			using var manager = CreateManager("single-file", storage);

			// Write 1 is the save, write 2 its metadata file: stored whole, then the call throws.
			storage.TearWrite(2, int.MaxValue);
			LogAssert.Expect(LogType.Warning, new Regex("metadata file couldn't be updated"));

			var result = await manager.SaveAsync(Slot, Shards(1), new SaveOptions(Bytes("one")));
			Assert.IsFalse(result.MetadataSaved);

			await manager.SaveAsync(Slot, Shards(2));

			Assert.AreEqual(None, await DescribeAsync(manager, null), "this instance wrote it, so it deletes it");
		});

		[UnityTest]
		public IEnumerator RestoringWithoutKeeping_InANewSession_RemovesTheReplacedSavesFile([ValueSource(nameof(Layouts))] string layout)
			=> AsyncTest.Run(async () =>
		{
			var memory = new MemoryStorage();

			using (var writer = CreateManager(layout, memory))
			{
				await writer.SaveAsync(Slot, Shards(1));
				await writer.SaveAsync(Slot, Shards(2), new SaveOptions(Bytes("two"), Old));
			}

			// A new session: old (no metadata) becomes the live save again.
			using var manager = CreateManager(layout, memory);
			await manager.RestoreVersionAsync(Slot, Old);

			Assert.AreEqual("a=1", Describe(await manager.LoadAsync(Slot)));
			Assert.AreEqual(None, await DescribeAsync(manager, null), "the file of the replaced save is gone");
		});

		[UnityTest]
		public IEnumerator ANewGameWithoutMetadata_OverASlotNotLoaded_RemovesTheOldFile([ValueSource(nameof(Layouts))] string layout)
			=> AsyncTest.Run(async () =>
		{
			var memory = new MemoryStorage();

			using (var writer = CreateManager(layout, memory))
				await writer.SaveAsync(Slot, Shards(1), new SaveOptions(Bytes("old game")));

			using var manager = CreateManager(layout, memory);
			await manager.SaveAsync(Slot, Shards(2));

			Assert.AreEqual(None, await DescribeAsync(manager, null));

			var slots = new List<SaveSlotInfo>();
			await new SaveSlotBrowser(memory, (ISlotKeyMapper)CreateLayout(layout, memory)).PopulateAsync(slots);
			Assert.IsFalse(slots.Single().HasMetadata, "a load screen sees no file either");
		});

		#endregion

		#region g3. A metadata pin that throws

		[UnityTest]
		public IEnumerator AMetadataPinThatThrows_StillLetsTheManagerRelease() => AsyncTest.Run(async () =>
		{
			var memory = new MemoryStorage();
			var manager = CreateManager("single-file", memory);
			using var owner = new UnpinnableMemory(new byte[] { 1, 2, 3 });

			try
			{
				await manager.SaveAsync(Slot, Shards(1), new SaveOptions(owner.Memory));
				Assert.Fail("The pin's failure didn't surface.");
			}
			catch (InvalidOperationException)
			{
			}

			manager.Dispose();

			Assert.IsTrue(memory.Disposed, "the failed save left the operation count, so the release ran");
		});

		#endregion

		#region g4. Reserved header fields

		[Test]
		public void ReservedHeaderFields_AreWrittenAsZero_EvenWhenADecodedEnvelopeCarriedSomething()
		{
			var envelope = SaveEnvelope.Create(0, Array.Empty<SerializedType>(), 0, Array.Empty<ShardRecord>());
			var bytes = Encode(envelope);

			// Sequence at 40, Flags at 52, Reserved at 56.
			BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(40), 7);
			BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(52), 9);
			BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(56), 11);

			var rewritten = Encode(EnvelopeCodec.Read(bytes, out _));

			Assert.AreEqual(0UL, BinaryPrimitives.ReadUInt64LittleEndian(rewritten.AsSpan(40)));
			Assert.AreEqual(0, BinaryPrimitives.ReadInt32LittleEndian(rewritten.AsSpan(52)));
			Assert.AreEqual(0UL, BinaryPrimitives.ReadUInt64LittleEndian(rewritten.AsSpan(56)));
		}

		[Test]
		public void AV5HeaderCutShort_IsRejectedAsTruncated()
		{
			var bytes = Encode(SaveEnvelope.Create(0, Array.Empty<SerializedType>(), 0, Array.Empty<ShardRecord>()));

			var exception = Assert.Throws<SaveCorruptedException>(() => EnvelopeCodec.Read(bytes.AsSpan(0, 40), out _));
			Assert.AreEqual(SaveCorruptedExceptionReason.EnvelopeTruncated, exception.Reason);
		}

		[Test]
		public void TheReservedSlotNameError_NamesTheMetadataShapes()
		{
			var exception = Assert.Throws<ArgumentException>(() => SlotVersionNames.ThrowIfReservedSlot("chapter/meta"));
			StringAssert.Contains("'meta'", exception.Message);
		}

		#endregion

		#region g5. Consistent checks and states

		[Test]
		public void Browser_RefusesABadVersion_AtTheCall()
		{
			var memory = new MemoryStorage();
			var browser = new SaveSlotBrowser(memory, new SingleFileSaveLayout(memory));

			Assert.Throws<ArgumentException>(() => browser.ReadMetadataAsync(Slot, "not-a-version"));
		}

		[UnityTest]
		public IEnumerator ACheckedRead_OfASaveThatCannotBeChecked_ReturnsTheFileUnverified([ValueSource(nameof(Layouts))] string layout)
			=> AsyncTest.Run(async () =>
		{
			var memory = new MemoryStorage();
			var storage = new FaultInjectingStorage(memory, ownsInner: false);
			using var manager = CreateManager(layout, storage);
			await manager.SaveAsync(Slot, Shards(1), new SaveOptions(Bytes("one")));

			// The save is corrupted: the file comes back, unchecked.
			memory.Data[Slot][memory.Data[Slot].Length - 1] ^= 0xFF;
			Assert.AreEqual("one Unverified", await DescribeAsync(manager, null));

			// The save can't be read at all (I/O, a decryption chain rejecting it): the same.
			storage.FailWhen((kind, key) => kind == Kind.Read && key == Slot);
			Assert.AreEqual("one Unverified", await DescribeAsync(manager, null));
		});

		[UnityTest]
		public IEnumerator ACheckedRead_OfACorruptSaveWithoutAFile_IsUnverified() => AsyncTest.Run(async () =>
		{
			var memory = new MemoryStorage();
			using var manager = CreateManager("single-file", memory);
			await manager.SaveAsync(Slot, Shards(1));

			memory.Data[Slot][memory.Data[Slot].Length - 1] ^= 0xFF;

			using var metadata = await manager.ReadMetadataAsync(Slot);
			Assert.IsFalse(metadata.Found);
			Assert.AreEqual(SlotMetadataState.Unverified, metadata.State, "a damaged save can't say it references none");
		});

		#endregion

		#region g6. Crashes during the metadata steps

		[UnityTest]
		public IEnumerator KeepingSaveWithMetadata_CrashingAtEveryStep_NeverMisreportsAFile([ValueSource(nameof(Layouts))] string layout,
			[Values(false, true)] bool movable) => AsyncTest.Run(async () =>
		{
			var baseline = new MemoryStorage();

			using (var writer = CreateManager(layout, baseline))
			{
				await writer.SaveAsync(Slot, Shards(1), new SaveOptions(Bytes("one")));
				await writer.SaveAsync(Slot, Shards(2), new SaveOptions(Bytes("two"), Old));
			}

			var counter = Wrap(Clone(baseline), movable);

			using (var manager = CreateManager(layout, counter))
				await manager.SaveAsync(Slot, Shards(3), new SaveOptions(Bytes("three"), Old));

			var steps = counter.Log.Count;
			var failures = new StringBuilder();

			for (var completed = 0; completed <= steps; completed++)
			{
				var memory = Clone(baseline);
				var faulty = Wrap(memory, movable, owns: false);

				using (var manager = CreateManager(layout, faulty))
				{
					faulty.CrashAfter(completed);

					try { await manager.SaveAsync(Slot, Shards(3), new SaveOptions(Bytes("three"), Old)); }
					catch (InjectedStorageFaultException exception) when (exception.IsCrash) { }
				}

				using (var manager = CreateManager(layout, memory))
				{
					var live = Describe(await manager.LoadAsync(Slot));
					var liveFile = await DescribeAsync(manager, null);
					var oldFile = await DescribeAsync(manager, Old);

					// A file reported as matching must be the one written with that save.
					var expected = live == "a=3" ? "three Matches" : "two Matches";
					var liveOk = liveFile == expected || liveFile.EndsWith("Stale", StringComparison.Ordinal);
					var oldOk = oldFile.EndsWith("Matches", StringComparison.Ordinal) || oldFile.EndsWith("Stale", StringComparison.Ordinal)
						|| oldFile == None;

					if ((live == "a=2" || live == "a=3") == false || liveOk == false || oldOk == false)
						failures.Append($"crash after {completed} of {steps}: live {live}, its file {liveFile}, old's file {oldFile}\n{faulty.DescribeLog()}\n");

					// The next save repairs whatever the crash left.
					await manager.SaveAsync(Slot, Shards(4), new SaveOptions(Bytes("four"), Old));

					if (await DescribeAsync(manager, null) != "four Matches")
						failures.Append($"crash after {completed}: the next save left {await DescribeAsync(manager, null)}\n");
				}
			}

			Assert.IsTrue(failures.Length == 0, $"{layout}, movable {movable}:\n{failures}");
		});

		#endregion

		#region Helpers

		private static SaveManager CreateManager(string layout, Core.IStorage storage)
			=> new(new UnityJsonSerializer(), CreateLayout(layout, storage));

		private static ISaveLayout CreateLayout(string layout, Core.IStorage storage)
			=> layout == "multi-file" ? new MultiFileSaveLayout(storage) : new SingleFileSaveLayout(storage);

		private static FaultInjectingStorage Wrap(MemoryStorage memory, bool movable, bool owns = true)
			=> movable ? new MovableFaultInjectingStorage(memory, owns) : new FaultInjectingStorage(memory, owns);

		private static List<IDataShard> Shards(int value) => new() { new TestShard(A, value) };

		private static ReadOnlyMemory<byte> Bytes(string text) => Encoding.UTF8.GetBytes(text);

		private static string Describe(IEnumerable<IDataShard> shards)
			=> string.Join(" ", shards.Cast<TestShard>().Select(s => $"a={s.value}"));

		private static async StringTask DescribeAsync(SaveManager manager, string version)
		{
			using var metadata = await manager.ReadMetadataAsync(Slot, version);

			if (metadata.Found == false)
				return metadata.State == SlotMetadataState.None ? None : $"(missing) {metadata.State}";

			return $"{Encoding.UTF8.GetString(metadata.Data.ToArray())} {metadata.State}";
		}

		private static int MetadataOperations(FaultInjectingStorage storage)
			=> storage.Log.Count(o => o.Key != null && o.Key.Contains("/meta"));

		private static MemoryStorage Clone(MemoryStorage source)
		{
			var clone = new MemoryStorage();
			foreach (var pair in source.Data)
				clone.Data[pair.Key] = (byte[])pair.Value.Clone();

			return clone;
		}

		private static byte[] Encode(in SaveEnvelope envelope)
		{
			using var writer = new Buffers.PooledArrayBufferWriter();
			EnvelopeCodec.Write(envelope, writer);
			return writer.WrittenSpan.ToArray();
		}

		/// <summary>Memory whose pin fails, as a disposed custom owner's might.</summary>
		private sealed class UnpinnableMemory : MemoryManager<byte>
		{
			private readonly byte[] _bytes;

			public UnpinnableMemory(byte[] bytes) => _bytes = bytes;

			public override Span<byte> GetSpan() => _bytes;

			public override MemoryHandle Pin(int elementIndex = 0) => throw new InvalidOperationException("Can't pin.");

			public override void Unpin() { }

			protected override void Dispose(bool disposing) { }
		}

		#endregion
	}
}
