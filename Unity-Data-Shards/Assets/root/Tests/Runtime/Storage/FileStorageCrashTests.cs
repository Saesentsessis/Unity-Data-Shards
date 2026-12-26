using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using NUnit.Framework;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Storage;
using Unity.Collections;
using UnityEngine.TestTools;
#if PERSISTENCE_HAS_UNITASK
using IntTask = Cysharp.Threading.Tasks.UniTask<int>;
using StringTask = Cysharp.Threading.Tasks.UniTask<string>;
using TaskType = Cysharp.Threading.Tasks.UniTask;
#else
using IntTask = System.Threading.Tasks.Task<int>;
using StringTask = System.Threading.Tasks.Task<string>;
using TaskType = System.Threading.Tasks.Task;
#endif

namespace Saesentsessis.Persistence.Tests
{
	/// <summary>
	/// <see cref="FileStorage"/>'s own crash safety: every file operation of a write and of a delete is
	/// failed in turn (and the <c>.tmp</c> write also torn halfway), and a fresh storage must then read the
	/// old save or the new one whole, or (for a delete or a first write) no save.
	/// </summary>
	public class FileStorageCrashTests
	{
		private const string Key = "slot";
		private const string Missing = "(none)";

		private static readonly byte[] Old = Encoding.UTF8.GetBytes("the previous save, whole");
		private static readonly byte[] New = Encoding.UTF8.GetBytes("the next save, longer than the previous one");

		private string _directory;

		[SetUp]
		public void SetUp()
		{
			_directory = Path.Combine(Path.GetTempPath(), "uds-crash-" + Guid.NewGuid().ToString("N"));
		}

		[TearDown]
		public void TearDown()
		{
			if (Directory.Exists(_directory))
				Directory.Delete(_directory, true);
		}

		[UnityTest]
		public IEnumerator Write_OverAnExistingSave_FollowsTheCrashSafeOrder() => AsyncTest.Run(async () =>
		{
			await WriteAsync(new FileStorage(_directory), Old);
			var files = new FaultingFileOperations();

			await WriteAsync(new FileStorage(_directory, null, files), New);

			CollectionAssert.AreEqual(new[]
			{
				"WriteAndFlush tmp",
				"Delete bak",
				"Move live -> bak",
				"Move tmp -> live",
				"Delete bak",
			}, files.Mutations, files.Describe());
		});

		[UnityTest]
		public IEnumerator Write_OverAnExistingSave_FailingAtEveryStep_LeavesTheOldOrTheNewSave([Values(false, true)] bool torn)
			=> AsyncTest.Run(async () =>
		{
			var steps = await CountWriteStepsAsync(withPrevious: true);
			var failures = new StringBuilder();

			for (var step = 0; step < steps; step++)
			{
				Reset();
				await WriteAsync(new FileStorage(_directory), Old);
				var files = new FaultingFileOperations { FailAt = step, Torn = torn };

				Assert.IsNotNull(await CatchAsync(() => WriteAsync(new FileStorage(_directory, null, files), New)),
					$"step {step}: the injected failure didn't surface.\n{files.Describe()}");

				var state = await ReadStateAsync();
				if (state != Describe(Old) && state != Describe(New))
					failures.Append($"failing step {step} of {steps}: read {state}\n{files.Describe()}\n");
			}

			Assert.IsTrue(failures.Length == 0, failures.ToString());
		});

		[UnityTest]
		public IEnumerator FirstWrite_FailingAtEveryStep_LeavesNoSaveOrTheNewOne([Values(false, true)] bool torn)
			=> AsyncTest.Run(async () =>
		{
			var steps = await CountWriteStepsAsync(withPrevious: false);
			var failures = new StringBuilder();

			for (var step = 0; step < steps; step++)
			{
				Reset();
				var files = new FaultingFileOperations { FailAt = step, Torn = torn };

				Assert.IsNotNull(await CatchAsync(() => WriteAsync(new FileStorage(_directory, null, files), New)),
					$"step {step}: the injected failure didn't surface.\n{files.Describe()}");

				var state = await ReadStateAsync();
				if (state != Missing && state != Describe(New))
					failures.Append($"failing step {step} of {steps}: read {state}\n{files.Describe()}\n");
			}

			Assert.IsTrue(failures.Length == 0, failures.ToString());
		});

		[UnityTest]
		public IEnumerator Delete_FailingAtEveryStep_LeavesTheSaveOrNothing() => AsyncTest.Run(async () =>
		{
			Reset();
			await WriteAsync(new FileStorage(_directory), Old);
			var counter = new FaultingFileOperations();
			await new FileStorage(_directory, null, counter).DeleteAsync(Key);
			var steps = counter.Count;
			var failures = new StringBuilder();

			for (var step = 0; step < steps; step++)
			{
				Reset();
				await WriteAsync(new FileStorage(_directory), Old);
				var files = new FaultingFileOperations { FailAt = step };

				Assert.IsNotNull(await CatchAsync(() => new FileStorage(_directory, null, files).DeleteAsync(Key)),
					$"step {step}: the injected failure didn't surface.\n{files.Describe()}");

				var state = await ReadStateAsync();
				if (state != Missing && state != Describe(Old))
					failures.Append($"failing step {step} of {steps}: read {state}\n{files.Describe()}\n");
			}

			Assert.IsTrue(failures.Length == 0, failures.ToString());
		});

		[UnityTest]
		public IEnumerator AfterAFailedWrite_TheNextWriteSucceeds_AndOnlyTheSaveIsListed() => AsyncTest.Run(async () =>
		{
			var steps = await CountWriteStepsAsync(withPrevious: true);
			var failures = new StringBuilder();

			for (var step = 0; step < steps; step++)
			{
				Reset();
				await WriteAsync(new FileStorage(_directory), Old);
				await CatchAsync(() => WriteAsync(new FileStorage(_directory, null, new FaultingFileOperations { FailAt = step }), New));

				var storage = new FileStorage(_directory);
				await WriteAsync(storage, New);
				var keys = new List<StorageKeyInfo>();
				await storage.PopulateAsync(keys);

				var state = await ReadStateAsync();
				if (state != Describe(New) || keys.Count != 1 || keys[0].Key != Key)
					failures.Append($"failing step {step}: then read {state}, listed {string.Join(", ", keys.Select(k => k.Key))}\n");
			}

			Assert.IsTrue(failures.Length == 0, failures.ToString());
		});

		private void Reset()
		{
			if (Directory.Exists(_directory))
				Directory.Delete(_directory, true);
		}

		private async IntTask CountWriteStepsAsync(bool withPrevious)
		{
			Reset();
			if (withPrevious)
				await WriteAsync(new FileStorage(_directory), Old);

			var files = new FaultingFileOperations();
			await WriteAsync(new FileStorage(_directory, null, files), New);
			return files.Count;
		}

		private async StringTask ReadStateAsync()
		{
			var storage = new FileStorage(_directory);
			var exists = await storage.ExistsAsync(Key);
			using var read = await storage.TryReadAsync(Key, Allocator.Persistent);

			if (read.Found != exists)
				return $"inconsistent: ExistsAsync {exists}, read found {read.Found}";

			return read.Found ? Describe(read.Data.ToArray()) : Missing;
		}

		private static string Describe(byte[] bytes) => "\"" + Encoding.UTF8.GetString(bytes) + "\"";

		private static async TaskType WriteAsync(IStorage storage, byte[] bytes)
		{
			var data = new NativeArray<byte>(bytes, Allocator.Persistent);
			try
			{
				await storage.WriteAsync(Key, data);
			}
			finally
			{
				data.Dispose();
			}
		}

		private static async System.Threading.Tasks.Task<Exception> CatchAsync(Func<TaskType> action)
		{
			try
			{
				await action();
				return null;
			}
			catch (IOException exception)
			{
				return exception;
			}
		}

		/// <summary>
		/// The real file system, recording every call and failing the one at index <see cref="FailAt"/>
		/// (an <see cref="IOException"/> before it runs, or for <see cref="Torn"/> a <c>.tmp</c> write cut in
		/// half first).
		/// </summary>
		private sealed class FaultingFileOperations : IFileOperations
		{
			private readonly List<string> _log = new();

			public int FailAt { get; set; } = -1;
			public bool Torn { get; set; }

			public int Count => _log.Count;

			/// <summary>Writes, moves and deletes, with paths reduced to live / tmp / bak.</summary>
			public IEnumerable<string> Mutations
				=> _log.Where(l => l.StartsWith("WriteAndFlush", StringComparison.Ordinal)
					|| l.StartsWith("Move", StringComparison.Ordinal)
					|| l.StartsWith("Delete", StringComparison.Ordinal));

			public string Describe() => string.Join("\n", _log.Select((l, i) => $"  {i}: {l}"));

			public bool FileExists(string path)
			{
				Step($"FileExists {Role(path)}");
				return PlatformFileOperations.Instance.FileExists(path);
			}

			public bool DirectoryExists(string path)
			{
				Step("DirectoryExists");
				return PlatformFileOperations.Instance.DirectoryExists(path);
			}

			public long FileLength(string path)
			{
				Step($"FileLength {Role(path)}");
				return PlatformFileOperations.Instance.FileLength(path);
			}

			public void CreateDirectory(string path)
			{
				Step("CreateDirectory");
				PlatformFileOperations.Instance.CreateDirectory(path);
			}

			public void WriteAndFlush(string path, ReadOnlySpan<byte> data)
			{
				if (Torn && _log.Count == FailAt)
				{
					_log.Add($"WriteAndFlush {Role(path)} (torn)");
					PlatformFileOperations.Instance.WriteAndFlush(path, data.Slice(0, data.Length / 2));
					throw new IOException($"Injected torn write of {Role(path)}.");
				}

				Step($"WriteAndFlush {Role(path)}");
				PlatformFileOperations.Instance.WriteAndFlush(path, data);
			}

			public void CopyAndFlush(string source, string destination)
			{
				Step($"CopyAndFlush {Role(source)} -> {Role(destination)}");
				PlatformFileOperations.Instance.CopyAndFlush(source, destination);
			}

			public void Move(string source, string destination)
			{
				Step($"Move {Role(source)} -> {Role(destination)}");
				PlatformFileOperations.Instance.Move(source, destination);
			}

			public void Delete(string path)
			{
				Step($"Delete {Role(path)}");
				PlatformFileOperations.Instance.Delete(path);
			}

			private void Step(string operation)
			{
				var index = _log.Count;
				_log.Add(operation);

				if (index == FailAt)
					throw new IOException($"Injected failure at step {index}: {operation}.");
			}

			private static string Role(string path)
			{
				if (path.EndsWith(".tmp", StringComparison.Ordinal))
					return "tmp";

				return path.EndsWith(".bak", StringComparison.Ordinal) ? "bak" : "live";
			}
		}
	}
}
