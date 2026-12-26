using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using NUnit.Framework;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Layout;
using Saesentsessis.Persistence.Serialization;
using Saesentsessis.Persistence.Storage;
using Unity.Collections;
using UnityEngine.TestTools;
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
	/// <see cref="FileStorage"/> with <c>verifyWrites</c>: a file that came out different from what was written, with
	/// no error from the system, fails the operation and leaves the old save alone.
	/// </summary>
	public class VerifiedWriteTests
	{
		private const string Key = "slot";
		private const string Other = "slot/old";

		private const string Old = "the previous save";
		private const string New = "the next save";

		private string _directory;

		[SetUp]
		public void SetUp()
			=> _directory = Path.Combine(Path.GetTempPath(), "uds-verify-" + Guid.NewGuid().ToString("N"));

		[TearDown]
		public void TearDown()
		{
			if (Directory.Exists(_directory))
				Directory.Delete(_directory, true);
		}

		[UnityTest]
		public IEnumerator Write_DamagedFile_ThrowsAndKeepsTheOldSave([Values] Damage damage,
			[Values] Operation operation)
			=> AsyncTest.Run(async () =>
		{
			await WriteAsync(new FileStorage(_directory), Key, Old);
			FileStorage storage = CreateStorage(damage);

			Assert.IsInstanceOf<IOException>(await CatchAsync(() => RunAsync(storage, operation)));

			Assert.AreEqual(Old, await ReadAsync(Key));
			Assert.IsNull(await ReadAsync(Other), "nothing was moved or copied");
		});

		[UnityTest]
		public IEnumerator Write_AfterADamagedOne_GoesThrough() => AsyncTest.Run(async () =>
		{
			await CatchAsync(() => WriteAsync(CreateStorage(Damage.FlippedBit), Key, Old));
			Assert.IsNull(await ReadAsync(Key), "a damaged first write is no save");

			await WriteAsync(CreateStorage(null), Key, New);
			Assert.AreEqual(New, await ReadAsync(Key));
		});

		[UnityTest]
		public IEnumerator Write_NotVerified_DoesNotNotice() => AsyncTest.Run(async () =>
		{
			var storage = new FileStorage(_directory, null, new DamagingFileOperations { Damage = Damage.FlippedBit });

			await WriteAsync(storage, Key, New);

			Assert.AreNotEqual(New, await ReadAsync(Key), "the damage the other tests rely on being found");
		});

		[UnityTest]
		public IEnumerator Write_IntactFile_StoresEverySize([Values(1, 16385, 1_000_003)] int size)
			=> AsyncTest.Run(async () =>
		{
			var text = new string('x', size);
			var storage = new FileStorage(_directory, verifyWrites: true);

			await WriteAsync(storage, Key, text);
			Assert.IsTrue(await storage.CopyAsync(Key, Other));

			Assert.AreEqual(text, await ReadAsync(Key));
			Assert.AreEqual(text, await ReadAsync(Other));
		});

		[Test]
		public void Write_Empty_DoesNotThrow()
		{
			var storage = new FileStorage(_directory, verifyWrites: true);

			using (var data = new NativeArray<byte>(0, Allocator.Persistent))
				Assert.DoesNotThrow(() => storage.Write(Key, data));

			Assert.AreEqual(0, new FileInfo(Path.Combine(_directory, Key + ".save")).Length);
		}

		[UnityTest]
		public IEnumerator Save_DamagedShardFile_FailsAndTheOldSaveLoads(
			[Values("single-file", "multi-file")] string layout)
			=> AsyncTest.Run(async () =>
		{
			var files = new DamagingFileOperations();
			var storage = new FileStorage(_directory, null, files, verifyWrites: true);
			ISaveLayout saveLayout = layout == "multi-file"
				? new MultiFileSaveLayout(storage)
				: new SingleFileSaveLayout(storage);
			using var manager = new SaveManager(new UnityJsonSerializer(), saveLayout);
			var shard = new TestShard(Guid.NewGuid(), 1);
			var shards = new List<IDataShard> { shard };
			await manager.SaveAsync(Key, shards);

			shard.value = 2;
			shard.MarkDirty();
			files.Damage = Damage.FlippedBit;
			Assert.IsInstanceOf<IOException>(await CatchAsync(async () => await manager.SaveAsync(Key, shards)));
			Assert.AreEqual(1, ((TestShard)(await manager.LoadAsync(Key))[0]).value);

			files.Damage = null;
			await manager.SaveAsync(Key, shards);
			Assert.AreEqual(2, ((TestShard)(await manager.LoadAsync(Key))[0]).value);
		});

		private static async System.Threading.Tasks.Task<Exception> CatchAsync(Func<TaskType> action)
		{
			try
			{
				await action();
				return null;
			}
			catch (Exception exception)
			{
				return exception;
			}
		}

		private static async TaskType WriteAsync(FileStorage storage, string key, string text)
		{
			using var data = new NativeArray<byte>(Encoding.UTF8.GetBytes(text), Allocator.Persistent);
			await storage.WriteAsync(key, data);
		}

		private static async TaskType RunAsync(FileStorage storage, Operation operation)
		{
			using var data = new NativeArray<byte>(Encoding.UTF8.GetBytes(New), Allocator.Persistent);

			switch (operation)
			{
				case Operation.WriteAsync: await storage.WriteAsync(Key, data); break;
				case Operation.WriteKeepingPreviousAsync:
					await storage.WriteKeepingPreviousAsync(Key, data, Other);
					break;
				case Operation.CopyAsync: await storage.CopyAsync(Key, Other); break;
				case Operation.Write: storage.Write(Key, data); break;
				case Operation.WriteKeepingPrevious: storage.WriteKeepingPrevious(Key, data, Other); break;
			}
		}

		private FileStorage CreateStorage(Damage? damage)
			=> new(_directory, null, new DamagingFileOperations { Damage = damage }, verifyWrites: true);

		private async StringTask ReadAsync(string key)
		{
			StorageReadResult result = await new FileStorage(_directory).TryReadAsync(key, Allocator.Persistent);

			if (result.Found == false)
				return null;

			using NativeArray<byte> data = result.Data;
			return Encoding.UTF8.GetString(data.ToArray());
		}

		public enum Damage
		{
			FlippedBit,
			MissingEnd,
			ExtraByte,
		}

		public enum Operation
		{
			WriteAsync,
			WriteKeepingPreviousAsync,
			CopyAsync,
			Write,
			WriteKeepingPrevious,
		}

		/// <summary>The platform's file operations, whose writes and copies come out damaged without an error.</summary>
		private sealed class DamagingFileOperations : IFileOperations
		{
			private static readonly IFileOperations Files = PlatformFileOperations.Instance;

			/// <summary>What to do to the next files; null leaves them intact.</summary>
			public Damage? Damage;

			public bool FileExists(string path) => Files.FileExists(path);

			public bool DirectoryExists(string path) => Files.DirectoryExists(path);

			public long FileLength(string path) => Files.FileLength(path);

			public void CreateDirectory(string path) => Files.CreateDirectory(path);

			public void WriteAndFlush(string path, ReadOnlySpan<byte> data)
			{
				Files.WriteAndFlush(path, data);
				Apply(path);
			}

			public void CopyAndFlush(string source, string destination)
			{
				Files.CopyAndFlush(source, destination);
				Apply(destination);
			}

			public void Move(string source, string destination) => Files.Move(source, destination);

			public void Delete(string path) => Files.Delete(path);

			private void Apply(string path)
			{
				if (Damage == null)
					return;

				byte[] bytes = File.ReadAllBytes(path);

				switch (Damage)
				{
					case VerifiedWriteTests.Damage.FlippedBit: bytes[^1] ^= 1; break;
					case VerifiedWriteTests.Damage.MissingEnd: Array.Resize(ref bytes, bytes.Length - 1); break;
					case VerifiedWriteTests.Damage.ExtraByte: Array.Resize(ref bytes, bytes.Length + 1); break;
				}

				File.WriteAllBytes(path, bytes);
			}
		}
	}
}
