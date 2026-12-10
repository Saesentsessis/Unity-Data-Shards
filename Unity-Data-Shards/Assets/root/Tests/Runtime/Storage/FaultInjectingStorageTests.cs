using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using NUnit.Framework;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Threading;
using Unity.Collections;
using UnityEngine.TestTools;
#if PERSISTENCE_HAS_UNITASK
using TaskType = Cysharp.Threading.Tasks.UniTask;
using BoolTask = Cysharp.Threading.Tasks.UniTask<bool>;
using StorageReadTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.Core.StorageReadResult>;
#else
using TaskType = System.Threading.Tasks.Task;
using BoolTask = System.Threading.Tasks.Task<bool>;
using StorageReadTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.Core.StorageReadResult>;
#endif
using Kind = Saesentsessis.Persistence.Tests.FaultInjectingStorage.OperationKind;
using Outcome = Saesentsessis.Persistence.Tests.FaultInjectingStorage.OperationOutcome;

namespace Saesentsessis.Persistence.Tests
{
	/// <summary>The fault-injecting double does what each fault promises, and nothing else.</summary>
	public class FaultInjectingStorageTests
	{
		private static readonly byte[] Payload = { 1, 2, 3, 4, 5, 6, 7, 8 };

		[UnityTest]
		public IEnumerator Log_RecordsEveryOperationInStartOrder() => AsyncTest.Run(async () =>
		{
			var memory = new MemoryStorage();
			using var storage = new FaultInjectingStorage(memory);

			await WriteAsync(storage, "a", Payload);
			using (var read = await storage.TryReadAsync("a", Allocator.Persistent)) { }
			await storage.ExistsAsync("a");
			await storage.PopulateAsync(new List<StorageKeyInfo>());
			await storage.DeleteAsync("a");

			Assert.AreEqual(5, storage.Log.Count, storage.DescribeLog());
			AssertOperation(storage.Log[0], Kind.Write, "a", Outcome.Completed, Payload.Length);
			AssertOperation(storage.Log[1], Kind.Read, "a", Outcome.Completed, Payload.Length);
			AssertOperation(storage.Log[2], Kind.Exists, "a", Outcome.Completed);
			AssertOperation(storage.Log[3], Kind.List, null, Outcome.Completed, 1);
			AssertOperation(storage.Log[4], Kind.Delete, "a", Outcome.Completed);
			Assert.IsFalse(memory.Data.ContainsKey("a"));
		});

		[UnityTest]
		public IEnumerator FailOn_SecondWrite_ThrowsAndStoresNothingForIt() => AsyncTest.Run(async () =>
		{
			var memory = new MemoryStorage();
			using var storage = new FaultInjectingStorage(memory).FailOn(Kind.Write, 2);

			await WriteAsync(storage, "first", Payload);
			var thrown = await CatchAsync(() => WriteAsync(storage, "second", Payload));
			await WriteAsync(storage, "third", Payload);

			Assert.IsNotNull(thrown);
			Assert.IsFalse(thrown.IsCrash);
			CollectionAssert.AreEquivalent(new[] { "first", "third" }, memory.Data.Keys);
			Assert.AreEqual(Outcome.Failed, storage.Log[1].Outcome, storage.DescribeLog());
		});

		[UnityTest]
		public IEnumerator FailWhen_MatchingKey_FailsEveryMatchingOperation() => AsyncTest.Run(async () =>
		{
			var memory = new MemoryStorage();
			memory.Data["slot"] = Payload;
			using var storage = new FaultInjectingStorage(memory).FailWhen((kind, key) => key == "slot");

			Assert.IsNotNull(await CatchAsync(() => ReadAndDisposeAsync(storage, "slot")));
			Assert.IsNotNull(await CatchAsync(() => WriteAsync(storage, "slot", Payload)));
			Assert.IsNotNull(await CatchAsync(() => storage.DeleteAsync("slot")));
			await WriteAsync(storage, "other", Payload);

			Assert.IsTrue(memory.Data.ContainsKey("slot"), "A failed delete must not reach the inner storage.");
			Assert.IsTrue(memory.Data.ContainsKey("other"));
		});

		[UnityTest]
		public IEnumerator TearWrite_StoresOnlyTheFirstBytesAndThrows() => AsyncTest.Run(async () =>
		{
			var memory = new MemoryStorage();
			using var storage = new FaultInjectingStorage(memory).TearWrite(1, 3);

			var thrown = await CatchAsync(() => WriteAsync(storage, "slot", Payload));

			Assert.IsNotNull(thrown);
			CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, memory.Data["slot"]);
			Assert.AreEqual(Outcome.Torn, storage.Log[0].Outcome);
		});

		[UnityTest]
		public IEnumerator LoseWrite_ReportsSuccessAndStoresNothing() => AsyncTest.Run(async () =>
		{
			var memory = new MemoryStorage();
			using var storage = new FaultInjectingStorage(memory).LoseWrite(1);

			await WriteAsync(storage, "slot", Payload);

			Assert.IsFalse(memory.Data.ContainsKey("slot"));
			Assert.AreEqual(Outcome.Lost, storage.Log[0].Outcome);
		});

		[UnityTest]
		public IEnumerator Delay_PostponesTheOperation() => AsyncTest.Run(async () =>
		{
			var memory = new MemoryStorage();
			using var storage = new FaultInjectingStorage(memory).Delay(Kind.Write, 60);

			var watch = Stopwatch.StartNew();
			await WriteAsync(storage, "slot", Payload);

			Assert.GreaterOrEqual(watch.ElapsedMilliseconds, 50);
			Assert.IsTrue(memory.Data.ContainsKey("slot"));
		});

		[UnityTest]
		public IEnumerator CrashAfter_RefusesEveryLaterOperationUntilRecover() => AsyncTest.Run(async () =>
		{
			var memory = new MemoryStorage();
			using var storage = new FaultInjectingStorage(memory).CrashAfter(2);

			await WriteAsync(storage, "one", Payload);
			await WriteAsync(storage, "two", Payload);
			var write = await CatchAsync(() => WriteAsync(storage, "three", Payload));
			var read = await CatchAsync(() => ReadAndDisposeAsync(storage, "one"));

			Assert.IsTrue(storage.HasCrashed);
			Assert.IsTrue(write is { IsCrash: true });
			Assert.IsTrue(read is { IsCrash: true }, "Reads are refused too: the process is gone.");
			CollectionAssert.AreEquivalent(new[] { "one", "two" }, memory.Data.Keys);
			Assert.AreEqual(Outcome.Refused, storage.Log[2].Outcome);

			storage.Recover();
			await WriteAsync(storage, "three", Payload);

			Assert.IsFalse(storage.HasCrashed);
			Assert.IsTrue(memory.Data.ContainsKey("three"));
		});

		[UnityTest]
		public IEnumerator CrashAfterZero_RefusesTheFirstOperation() => AsyncTest.Run(async () =>
		{
			var memory = new MemoryStorage();
			using var storage = new FaultInjectingStorage(memory).CrashAfter(0);

			Assert.IsNotNull(await CatchAsync(() => WriteAsync(storage, "slot", Payload)));
			Assert.AreEqual(0, memory.Data.Count);
		});

		[UnityTest]
		public IEnumerator Populate_OverAStorageThatCannotList_ThrowsNotSupported() => AsyncTest.Run(async () =>
		{
			using var storage = new FaultInjectingStorage(new UnlistableStorage());

			NotSupportedException thrown = null;
			try { await storage.PopulateAsync(new List<StorageKeyInfo>()); }
			catch (NotSupportedException exception) { thrown = exception; }

			Assert.IsNotNull(thrown);
		});

		[Test]
		public void Dispose_DisposesTheInnerStorage_UnlessToldNotTo()
		{
			var owned = new MemoryStorage();
			new FaultInjectingStorage(owned).Dispose();

			var borrowed = new MemoryStorage();
			new FaultInjectingStorage(borrowed, ownsInner: false).Dispose();

			Assert.IsTrue(owned.Disposed);
			Assert.IsFalse(borrowed.Disposed);
		}

		private static async TaskType WriteAsync(IStorage storage, string key, byte[] bytes)
		{
			var data = new NativeArray<byte>(bytes, Allocator.Persistent);
			try
			{
				await storage.WriteAsync(key, data);
			}
			finally
			{
				data.Dispose();
			}
		}

		private static async TaskType ReadAndDisposeAsync(IStorage storage, string key)
		{
			using var read = await storage.TryReadAsync(key, Allocator.Persistent);
		}

		private static async System.Threading.Tasks.Task<InjectedStorageFaultException> CatchAsync(Func<TaskType> action)
		{
			try
			{
				await action();
				return null;
			}
			catch (InjectedStorageFaultException exception)
			{
				return exception;
			}
		}

		private static void AssertOperation(FaultInjectingStorage.Operation operation, Kind kind, string key, Outcome outcome,
			int length = -1)
		{
			Assert.AreEqual(kind, operation.Kind, operation.ToString());
			Assert.AreEqual(key, operation.Key, operation.ToString());
			Assert.AreEqual(outcome, operation.Outcome, operation.ToString());
			Assert.AreEqual(length, operation.Length, operation.ToString());
		}

		/// <summary>A storage that isn't <see cref="IListableStorage"/>.</summary>
		private sealed class UnlistableStorage : IStorage
		{
			public StorageReadTask TryReadAsync(string key, Allocator allocator, CancellationToken cancellation = default)
				=> PersistenceTask.FromResult(StorageReadResult.NotFound);

			public TaskType WriteAsync(string key, NativeArray<byte> data, CancellationToken cancellation = default)
				=> PersistenceTask.CompletedTask;

			public BoolTask ExistsAsync(string key, CancellationToken cancellation = default)
				=> PersistenceTask.FromResult(false);

			public TaskType DeleteAsync(string key, CancellationToken cancellation = default)
				=> PersistenceTask.CompletedTask;

			public void Dispose() { }
		}
	}
}
