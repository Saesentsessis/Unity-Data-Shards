using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Layout;
using Saesentsessis.Persistence.Serialization;
using UnityEngine.TestTools;

namespace Saesentsessis.Persistence.Tests
{
	/// <summary>
	/// Structural damage that survives the checksum. xxHash3 is unkeyed, so a file can be edited and
	/// re-sealed; every case here does exactly that and then pins which
	/// <see cref="SaveCorruptedExceptionReason"/> the reader reports.
	/// </summary>
	public class CorruptionReasonTests
	{
		private const string Slot = "damaged-slot";

		// [id:16][offset:4][length:4], as SingleFileSaveLayout writes each blob range.
		private const int RangeSize = 24;
		private const int RangeOffsetField = 16;
		private const int RangeLengthField = 20;

		private static List<IDataShard> TwoShards() => new()
		{
			new TestShard(Guid.NewGuid(), 1, "one"),
			new TestShard(Guid.NewGuid(), 2, "two")
		};

		/// <summary>
		/// Edits a single-file save and re-seals it. The callback receives the file and the offset
		/// of the range count, the first field after the envelope.
		/// </summary>
		private static void Doctor(MemoryStorage storage, Action<byte[], int> edit)
		{
			var file = storage.Data[Slot];
			EnvelopeCodec.Read(file, out var rangeCountOffset);

			edit(file, rangeCountOffset);
			EnvelopeCodec.PatchChecksum(file);
		}

		private static void WriteInt(byte[] file, int offset, int value)
			=> BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(offset), value);

		#region Single-file layout

		[UnityTest]
		public IEnumerator SingleFile_RangeCountDisagreesWithRecords_ReportsRecordCountOverflow() => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();
			using var manager = new SaveManager(new UnityJsonSerializer(), new SingleFileSaveLayout(storage));
			await manager.SaveAsync(Slot, TwoShards());

			Doctor(storage, (file, rangeCount) => WriteInt(file, rangeCount, 1));

			SaveCorruptedException caught = null;
			try { await manager.LoadAsync(Slot); }
			catch (SaveCorruptedException e) { caught = e; }

			Assert.IsNotNull(caught);
			Assert.AreEqual(SaveCorruptedExceptionReason.RecordCountOverflow, caught.Reason);
		});

		[UnityTest]
		public IEnumerator SingleFile_PayloadLengthPastTheEnd_ReportsTruncatedFile() => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();
			using var manager = new SaveManager(new UnityJsonSerializer(), new SingleFileSaveLayout(storage));
			await manager.SaveAsync(Slot, TwoShards());

			Doctor(storage, (file, rangeCount) =>
			{
				var payloadLength = rangeCount + 4 + 2 * RangeSize;
				WriteInt(file, payloadLength, file.Length);
			});

			SaveCorruptedException caught = null;
			try { await manager.LoadAsync(Slot); }
			catch (SaveCorruptedException e) { caught = e; }

			Assert.IsNotNull(caught, "A declared payload longer than the file must not be allocated or read.");
			Assert.AreEqual(SaveCorruptedExceptionReason.TruncatedFile, caught.Reason);
		});

		[UnityTest]
		public IEnumerator SingleFile_NegativePayloadLength_ReportsTruncatedFile() => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();
			using var manager = new SaveManager(new UnityJsonSerializer(), new SingleFileSaveLayout(storage));
			await manager.SaveAsync(Slot, TwoShards());

			Doctor(storage, (file, rangeCount) => WriteInt(file, rangeCount + 4 + 2 * RangeSize, -1));

			SaveCorruptedException caught = null;
			try { await manager.LoadAsync(Slot); }
			catch (SaveCorruptedException e) { caught = e; }

			Assert.IsNotNull(caught);
			Assert.AreEqual(SaveCorruptedExceptionReason.TruncatedFile, caught.Reason);
		});

		[UnityTest]
		public IEnumerator SingleFile_BlobRangeOutsideThePayload_ReportsTruncatedFile(
			[Values(RangeOffsetField, RangeLengthField)] int field,
			[Values(int.MaxValue, -1)] int value) => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();
			using var manager = new SaveManager(new UnityJsonSerializer(), new SingleFileSaveLayout(storage));
			await manager.SaveAsync(Slot, TwoShards());

			// The second range, so the first one stays valid and the loop has to reach it.
			Doctor(storage, (file, rangeCount) => WriteInt(file, rangeCount + 4 + RangeSize + field, value));

			SaveCorruptedException caught = null;
			try { await manager.LoadAsync(Slot); }
			catch (SaveCorruptedException e) { caught = e; }

			Assert.IsNotNull(caught, "A blob range must be bounds-checked before it is used to slice the payload.");
			Assert.AreEqual(SaveCorruptedExceptionReason.TruncatedFile, caught.Reason);
		});

		[UnityTest]
		public IEnumerator SingleFile_RangeIdsSwapped_ReportsCorruptedLayout() => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();
			using var manager = new SaveManager(new UnityJsonSerializer(), new SingleFileSaveLayout(storage));
			await manager.SaveAsync(Slot, TwoShards());

			// Every field is individually valid; only the pairing of records to blobs is wrong, so
			// the layout cannot see it. SaveManager has to, or shard A loads shard B's data.
			Doctor(storage, (file, rangeCount) =>
			{
				var first = rangeCount + 4;
				var second = first + RangeSize;
				var id = new byte[16];

				Array.Copy(file, first, id, 0, 16);
				Array.Copy(file, second, file, first, 16);
				Array.Copy(id, 0, file, second, 16);
			});

			SaveCorruptedException caught = null;
			try { await manager.LoadAsync(Slot); }
			catch (SaveCorruptedException e) { caught = e; }

			Assert.IsNotNull(caught, "A record paired with another shard's blob must never be deserialized.");
			Assert.AreEqual(SaveCorruptedExceptionReason.CorruptedLayout, caught.Reason);
		});

		[UnityTest]
		public IEnumerator SingleFile_Undamaged_StillLoadsAfterResealing() => AsyncTest.Run(async () =>
		{
			// Guards the helper itself: if Doctor broke the file by merely re-sealing it, every test
			// above would pass for the wrong reason.
			var storage = new MemoryStorage();
			using var manager = new SaveManager(new UnityJsonSerializer(), new SingleFileSaveLayout(storage));
			await manager.SaveAsync(Slot, TwoShards());

			Doctor(storage, (_, _) => { });

			Assert.AreEqual(2, (await manager.LoadAsync(Slot)).Count);
		});

		#endregion

		#region Multi-file layout

		[UnityTest]
		public IEnumerator MultiFile_MissingShardFile_ReportsMissingFile() => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();
			using var manager = new SaveManager(new UnityJsonSerializer(), new MultiFileSaveLayout(storage));
			await manager.SaveAsync(Slot, TwoShards());

			storage.Data.Remove(storage.Data.Keys.First(key => key != Slot));

			SaveCorruptedException caught = null;
			try { await manager.LoadAsync(Slot); }
			catch (SaveCorruptedException e) { caught = e; }

			Assert.IsNotNull(caught);
			Assert.AreEqual(SaveCorruptedExceptionReason.MissingFile, caught.Reason);
		});

		[UnityTest]
		public IEnumerator MultiFile_ShardFileShorterThanItsChecksum_ReportsTruncation(
			[Values(1, 7)] int length) => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();
			using var manager = new SaveManager(new UnityJsonSerializer(), new MultiFileSaveLayout(storage));
			await manager.SaveAsync(Slot, TwoShards());

			storage.Data[storage.Data.Keys.First(key => key != Slot)] = new byte[length];

			SaveCorruptedException caught = null;
			try { await manager.LoadAsync(Slot); }
			catch (SaveCorruptedException e) { caught = e; }

			Assert.IsNotNull(caught, "A shard file too short to hold its hash must not be sliced.");
			Assert.AreEqual(SaveCorruptedExceptionReason.EnvelopeTruncated, caught.Reason);
		});

		#endregion

		#region Envelope codec

		[UnityTest]
		public IEnumerator Codec_RecordCountOverCap_ReportsRecordCountOverflow() => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();
			using var manager = new SaveManager(new UnityJsonSerializer(), new SingleFileSaveLayout(storage));
			await manager.SaveAsync(Slot, TwoShards());

			// Header: [Checksum:8][FormatVersion:4][Magic:4][TimestampUtc:8][TypeCount:4][RecordCount:4].
			var file = storage.Data[Slot];
			WriteInt(file, 28, 2_000_000);

			SaveCorruptedException caught = null;
			try { EnvelopeCodec.Read(file, out _); }
			catch (SaveCorruptedException e) { caught = e; }

			Assert.IsNotNull(caught, "A hostile record count must be refused before any array is sized from it.");
			Assert.AreEqual(SaveCorruptedExceptionReason.RecordCountOverflow, caught.Reason);
		});

		[UnityTest]
		public IEnumerator Codec_NegativeCounts_AreRefused([Values(24, 28)] int countField) => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();
			using var manager = new SaveManager(new UnityJsonSerializer(), new SingleFileSaveLayout(storage));
			await manager.SaveAsync(Slot, TwoShards());

			var file = storage.Data[Slot];
			WriteInt(file, countField, -1);

			Assert.Throws<SaveCorruptedException>(() => EnvelopeCodec.Read(file, out _),
				"A negative count must not reach an array allocation.");
		});

		#endregion
	}
}
