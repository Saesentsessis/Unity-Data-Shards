using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using NUnit.Framework;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Storage;
using Saesentsessis.Persistence.Storage.Transforms;
using Unity.Collections;
using UnityEngine.TestTools;
#if PERSISTENCE_HAS_UNITASK
using StringTask = Cysharp.Threading.Tasks.UniTask<string>;
#else
using StringTask = System.Threading.Tasks.Task<string>;
#endif

namespace Saesentsessis.Persistence.Tests
{
	/// <summary>
	/// <see cref="ISynchronousStorage"/> on <see cref="FileStorage"/> and <see cref="TransformStorage"/>: what one side
	/// writes the other reads, the <c>.bak</c> restore, keeping, moving, deleting and listing.
	/// </summary>
	public class SynchronousStorageTests
	{
		private const string Missing = "(none)";

		private string _directory;

		[SetUp]
		public void SetUp() => _directory = Path.Combine(Path.GetTempPath(), "uds-sync-" + Guid.NewGuid().ToString("N"));

		[TearDown]
		public void TearDown()
		{
			if (Directory.Exists(_directory))
				Directory.Delete(_directory, true);
		}

		[UnityTest]
		public IEnumerator SynchronousMembers_WrittenEitherWay_ReadTheOtherWay([Values(false, true)] bool chained) => AsyncTest.Run(async () =>
		{
			using var storage = Create(chained);
			var synchronous = (ISynchronousStorage)storage;

			Write(synchronous, "a", "written synchronously");
			Assert.AreEqual("written synchronously", await ReadAsync(storage, "a"));

			using (var data = Bytes("written asynchronously"))
				await storage.WriteAsync("b", data);

			Assert.AreEqual("written asynchronously", Read(synchronous, "b"));
			Assert.AreEqual(Missing, Read(synchronous, "c"));
		});

		[Test]
		public void TryRead_LiveFileMissing_RestoresTheBak()
		{
			var storage = new FileStorage(_directory);
			Write(storage, "a", "the previous save");
			File.Move(Path.Combine(_directory, "a.save"), Path.Combine(_directory, "a.save.bak"));

			Assert.AreEqual("the previous save", Read(storage, "a"));
			Assert.IsTrue(File.Exists(Path.Combine(_directory, "a.save")));
		}

		[Test]
		public void SynchronousMembers_KeepMoveDeleteList_BehaveLikeTheAsyncOnes([Values(false, true)] bool chained)
		{
			using var storage = Create(chained);
			var synchronous = (ISynchronousStorage)storage;

			Assert.IsFalse(WriteKeeping(synchronous, "a", "first", "a/old"), "nothing to keep yet");
			Assert.IsTrue(WriteKeeping(synchronous, "a", "second", "a/old"));
			Assert.AreEqual("second", Read(synchronous, "a"));
			Assert.AreEqual("first", Read(synchronous, "a/old"));

			Assert.IsTrue(synchronous.Move("a/old", "b"));
			Assert.IsFalse(synchronous.Move("a/old", "c"), "nothing left to move");
			Assert.AreEqual("first", Read(synchronous, "b"));

			synchronous.Delete("b");
			synchronous.Delete("b");
			Assert.AreEqual(Missing, Read(synchronous, "b"));

			var keys = new List<StorageKeyInfo>();
			Assert.AreEqual(1, synchronous.Populate(keys));
			CollectionAssert.AreEquivalent(new[] { "a" }, keys.Select(k => k.Key));
		}

		private IStorage Create(bool chained)
			=> chained ? new TransformStorage(new FileStorage(_directory), new XorTransform((byte)0x5A)) : new FileStorage(_directory);

		private static NativeArray<byte> Bytes(string text) => new(Encoding.UTF8.GetBytes(text), Allocator.Persistent);

		private static void Write(ISynchronousStorage storage, string key, string text)
		{
			using var data = Bytes(text);
			storage.Write(key, data);
		}

		private static bool WriteKeeping(ISynchronousStorage storage, string key, string text, string previousKey)
		{
			using var data = Bytes(text);
			return storage.WriteKeepingPrevious(key, data, previousKey);
		}

		private static string Read(ISynchronousStorage storage, string key)
		{
			using var read = storage.TryRead(key, Allocator.Persistent);
			return read.Found ? Encoding.UTF8.GetString(read.Data.ToArray()) : Missing;
		}

		private static async StringTask ReadAsync(IStorage storage, string key)
		{
			using var read = await storage.TryReadAsync(key, Allocator.Persistent);
			return read.Found ? Encoding.UTF8.GetString(read.Data.ToArray()) : Missing;
		}
	}
}
