using System;
using System.Collections;
using System.Collections.Generic;
using NUnit.Framework;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Layout;
using Saesentsessis.Persistence.Serialization;
using Saesentsessis.Persistence.Storage;
using Unity.Collections;
using UnityEngine;
using UnityEngine.TestTools;

namespace Saesentsessis.Persistence.Tests
{
	/// <summary>
	/// Reads and writes through the real <see cref="PlayerPrefs"/> store. Every key carries a
	/// postfix unique to the run and is deleted afterwards, so nothing of the project's own
	/// preferences is touched.
	/// </summary>
	public class PlayerPrefsStorageTests
	{
		// No flush per write: these tests do not need the store on disk, and a flush is a
		// synchronous write of the whole preferences store.
		private const PlayerPrefsStorage.Options NoFlush = 0;

		private readonly List<string> _rawKeys = new();
		private string _postfix;

		[SetUp]
		public void SetUp()
		{
			_postfix = ".uds-test-" + Guid.NewGuid().ToString("N");
		}

		[TearDown]
		public void TearDown()
		{
			foreach (var key in _rawKeys)
				PlayerPrefs.DeleteKey(key);

			_rawKeys.Clear();
		}

		/// <summary>Registers the raw PlayerPrefs name a storage key ends up under, for cleanup.</summary>
		private string Track(string key, bool postfixed = true)
		{
			_rawKeys.Add(postfixed ? key + _postfix : key);
			return key;
		}

		private static NativeArray<byte> Bytes(int length)
		{
			var data = new NativeArray<byte>(length, Allocator.Persistent, NativeArrayOptions.UninitializedMemory);

			for (var i = 0; i < length; i++)
				data[i] = (byte)(i * 31 + 7);

			return data;
		}

		[UnityTest]
		public IEnumerator WriteRead_RoundTripsEveryPaddingCase(
			[Values(1, 2, 3, 4, 5, 255, 256, 1000)] int length) => AsyncTest.Run(async () =>
		{
			using var storage = new PlayerPrefsStorage(_postfix, NoFlush);
			var key = Track("slot");
			var data = Bytes(length);

			try
			{
				await storage.WriteAsync(key, data);
				var read = await storage.TryReadAsync(key, Allocator.Persistent);

				try
				{
					// Base64 pads to a multiple of four characters; the decoded length is derived
					// from that padding, so each remainder has to be exact.
					Assert.IsTrue(read.Found);
					CollectionAssert.AreEqual(data.ToArray(), read.Data.ToArray());
				}
				finally
				{
					read.Dispose();
				}
			}
			finally
			{
				data.Dispose();
			}
		});

		[UnityTest]
		public IEnumerator TryRead_MissingKey_ReportsNotFound() => AsyncTest.Run(async () =>
		{
			using var storage = new PlayerPrefsStorage(_postfix, NoFlush);

			var read = await storage.TryReadAsync("never-written", Allocator.Persistent);

			Assert.IsFalse(read.Found);
			Assert.DoesNotThrow(() => read.Dispose(), "A not-found result must be safe to dispose.");
		});

		[UnityTest]
		public IEnumerator Write_EmptyPayload_ReadsBackAsNotFound() => AsyncTest.Run(async () =>
		{
			using var storage = new PlayerPrefsStorage(_postfix, NoFlush);
			var key = Track("empty");
			var data = new NativeArray<byte>(0, Allocator.Persistent);

			try
			{
				await storage.WriteAsync(key, data);
				var read = await storage.TryReadAsync(key, Allocator.Persistent);

				// An empty value and no value are the same thing to a reader: there is no save.
				Assert.IsFalse(read.Found);
				read.Dispose();
			}
			finally
			{
				data.Dispose();
			}
		});

		[UnityTest]
		public IEnumerator ExistsAndDelete_FollowTheStoredKey() => AsyncTest.Run(async () =>
		{
			using var storage = new PlayerPrefsStorage(_postfix, NoFlush);
			var key = Track("slot");
			var data = Bytes(8);

			try
			{
				Assert.IsFalse(await storage.ExistsAsync(key));

				await storage.WriteAsync(key, data);
				Assert.IsTrue(await storage.ExistsAsync(key));

				await storage.DeleteAsync(key);
				Assert.IsFalse(await storage.ExistsAsync(key));
				Assert.IsFalse((await storage.TryReadAsync(key, Allocator.Persistent)).Found);
			}
			finally
			{
				data.Dispose();
			}
		});

		[UnityTest]
		public IEnumerator Delete_MissingKey_DoesNotThrow() => AsyncTest.Run(async () =>
		{
			using var storage = new PlayerPrefsStorage(_postfix, NoFlush);

			await storage.DeleteAsync("never-written");
		});

		[UnityTest]
		public IEnumerator Write_Twice_KeepsTheSecondValue() => AsyncTest.Run(async () =>
		{
			using var storage = new PlayerPrefsStorage(_postfix, NoFlush);
			var key = Track("slot");
			var first = Bytes(100);
			var second = Bytes(10);

			try
			{
				await storage.WriteAsync(key, first);
				await storage.WriteAsync(key, second);

				var read = await storage.TryReadAsync(key, Allocator.Persistent);

				try
				{
					CollectionAssert.AreEqual(second.ToArray(), read.Data.ToArray(),
						"A shorter overwrite must not leave the tail of the longer value behind.");
				}
				finally
				{
					read.Dispose();
				}
			}
			finally
			{
				first.Dispose();
				second.Dispose();
			}
		});

		[UnityTest]
		public IEnumerator Postfix_IsAppendedToThePlayerPrefsKey() => AsyncTest.Run(async () =>
		{
			using var storage = new PlayerPrefsStorage(_postfix, NoFlush);
			var key = Track("slot-" + Guid.NewGuid().ToString("N"));
			var data = Bytes(8);

			try
			{
				await storage.WriteAsync(key, data);
			}
			finally
			{
				data.Dispose();
			}

			Assert.IsTrue(PlayerPrefs.HasKey(key + _postfix), "The postfix is what keeps saves apart from other prefs.");
			Assert.IsFalse(PlayerPrefs.HasKey(key), "Nothing may be written under the bare key.");
		});

		[UnityTest]
		public IEnumerator NoPostfix_StoresUnderTheKeyItself() => AsyncTest.Run(async () =>
		{
			using var storage = new PlayerPrefsStorage(null, NoFlush);
			var key = Track("uds-test-bare-" + Guid.NewGuid().ToString("N"), postfixed: false);
			var data = Bytes(8);

			try
			{
				await storage.WriteAsync(key, data);
				Assert.IsTrue(PlayerPrefs.HasKey(key));
				Assert.IsTrue(await storage.ExistsAsync(key));
			}
			finally
			{
				data.Dispose();
			}
		});

		[UnityTest]
		public IEnumerator TwoStoragesWithDifferentPostfixes_DoNotSeeEachOthersKeys() => AsyncTest.Run(async () =>
		{
			var otherPostfix = _postfix + "-other";
			using var first = new PlayerPrefsStorage(_postfix, NoFlush);
			using var second = new PlayerPrefsStorage(otherPostfix, NoFlush);
			var key = Track("slot");
			var data = Bytes(8);

			try
			{
				await first.WriteAsync(key, data);

				Assert.IsFalse(await second.ExistsAsync(key));
			}
			finally
			{
				data.Dispose();
			}
		});

		[UnityTest]
		public IEnumerator TryRead_ValueThatIsNotBase64_Throws() => AsyncTest.Run(async () =>
		{
			using var storage = new PlayerPrefsStorage(_postfix, NoFlush);
			var key = Track("damaged");

			// Another tool, or a hand edit, wrote something this storage never would.
			PlayerPrefs.SetString(key + _postfix, "not*base64*at*all");

			var threw = false;
			try { (await storage.TryReadAsync(key, Allocator.Persistent)).Dispose(); }
			catch (InvalidOperationException) { threw = true; }

			Assert.IsTrue(threw, "A value that cannot be decoded must not come back as bytes.");
		});

		[Test]
		public void Dispose_DefaultConfiguration_DoesNotThrow()
		{
			// No postfix means no key cache is allocated; Dispose once dereferenced it anyway.
			var storage = new PlayerPrefsStorage();

			Assert.DoesNotThrow(() => storage.Dispose());
		}

		[Test]
		public void Dispose_Twice_DoesNotThrow()
		{
			var storage = new PlayerPrefsStorage(_postfix, NoFlush);

			storage.Dispose();

			Assert.DoesNotThrow(() => storage.Dispose());
		}

		[Test]
		public void SlotMapping_EmptyKey_IsNotASlot()
		{
			using var storage = new PlayerPrefsStorage(_postfix, NoFlush);

			Assert.IsFalse(storage.TryGetSlot(ReadOnlySpan<char>.Empty, out _));
		}

		[UnityTest]
		public IEnumerator EndToEnd_SaveManagerOverPlayerPrefs_RoundTrips(
			[Values(false, true)] bool flushOnWrite) => AsyncTest.Run(async () =>
		{
			var options = flushOnWrite ? PlayerPrefsStorage.Options.FlushOnWrite : NoFlush;
			var storage = new PlayerPrefsStorage(_postfix, options);
			var slot = Track("slot");
			var id = Guid.NewGuid();

			using var manager = new SaveManager(new UnityJsonSerializer(), new SingleFileSaveLayout(storage));

			await manager.SaveAsync(slot, new List<IDataShard> { new TestShard(id, 9, "nine"), new TestShard(Guid.NewGuid(), 10) });

			Assert.IsTrue(await manager.ExistsAsync(slot));

			var loaded = (await manager.LoadAsync(slot)).AsShardStore();
			Assert.AreEqual(2, loaded.Count);
			Assert.IsTrue(loaded.TryGet<TestShard>(id, out var shard));
			Assert.AreEqual(9, shard.value);
			Assert.AreEqual("nine", shard.text);

			await manager.DeleteAsync(slot);
			Assert.IsFalse(PlayerPrefs.HasKey(slot + _postfix));
		});

		[Test]
		public void SynchronousMembers_RoundTrip_KeepAndMove()
		{
			using var storage = new PlayerPrefsStorage(_postfix, NoFlush);
			var a = Track("a");
			var previous = Track("a/old");
			var moved = Track("b");

			using (var first = Bytes(16))
				Assert.IsFalse(storage.WriteKeepingPrevious(a, first, previous), "nothing to keep yet");

			using (var second = Bytes(24))
				Assert.IsTrue(storage.WriteKeepingPrevious(a, second, previous));

			using (var read = storage.TryRead(a, Allocator.Persistent))
				Assert.AreEqual(24, read.Data.Length);

			using (var kept = storage.TryRead(previous, Allocator.Persistent))
				Assert.AreEqual(16, kept.Data.Length, "the previous value, copied");

			Assert.IsTrue(storage.Move(previous, moved));
			Assert.IsFalse(storage.Move(previous, moved), "nothing left to move");
			Assert.IsFalse(storage.TryRead(previous, Allocator.Persistent).Found);

			storage.Delete(moved);
			Assert.IsFalse(storage.TryRead(moved, Allocator.Persistent).Found);
			Assert.IsTrue(storage.SupportsSynchronous);
		}
	}
}
