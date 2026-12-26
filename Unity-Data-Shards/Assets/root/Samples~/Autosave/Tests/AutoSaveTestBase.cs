using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Layout;
using Saesentsessis.Persistence.Serialization;
using Saesentsessis.Persistence.Threading;
#if PERSISTENCE_HAS_UNITASK
using TaskType = Cysharp.Threading.Tasks.UniTask;
#else
using TaskType = System.Threading.Tasks.Task;
#endif

namespace Saesentsessis.Persistence.Samples.Autosave.Tests
{
	/// <summary>
	/// What the Autosave tests share: a clock and a quit the test drives, a storage in memory, and a clean runtime
	/// after each test. The timers are advanced by hand, with an interval the real PlayerLoop never reaches.
	/// </summary>
	public abstract class AutoSaveTestBase
	{
		protected const string Slot = "autosave";

		protected static readonly TimeSpan Interval = TimeSpan.FromSeconds(1000);
		protected static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

		private static readonly Guid Id = new("a0705a7e-0000-4000-8000-000000000001");
		private static readonly DateTime Start = new(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc);

		private protected InMemoryStorage Storage;
		protected SaveManager Manager;
		protected DateTime Now;

		/// <summary>How often the application was told to quit.</summary>
		protected int Quits;

		[SetUp]
		public void SetUp()
		{
			Now = Start;
			Quits = 0;
			Storage = new InMemoryStorage();
			Manager = CreateManager(Storage);
			AutoSaveRuntime.UtcNow = () => Now;
			AutoSaveRuntime.Quit = () => Quits++;
		}

		[TearDown]
		public void TearDown()
		{
			AutoSaveRuntime.Shutdown();
			Manager.Dispose();
		}

		private protected static SaveManager CreateManager(InMemoryStorage storage, string layout = "multi-file")
		{
			ISaveLayout saveLayout = layout == "multi-file" ? new MultiFileSaveLayout(storage) : new SingleFileSaveLayout(storage);
			return new SaveManager(new UnityJsonSerializer(), saveLayout);
		}

		protected static AutoSaveSettings Settings(AutoSaveTriggers triggers, int maxAutosaves = 3, string slot = Slot)
			=> new(slot, Interval, maxAutosaves, triggers);

		protected static List<IDataShard> Shards(int value) => new() { new ProgressShard(Id, value) };

		protected static void Set(IReadOnlyList<IDataShard> shards, int value) => ((ProgressShard)shards[0]).value = value;

		protected static async TaskType IdleAsync(AutoSaver saver)
		{
			await WaitUntilAsync(() => saver.IsValid == false || saver.IsSaving == false);
		}

		protected static async TaskType WaitUntilAsync(Func<bool> condition)
		{
			for (int frame = 0; frame < 600 && condition() == false; frame++)
				await PersistenceTask.Yield();

			Assert.IsTrue(condition(), "timed out");
		}

		protected static async TaskType FramesAsync(int count)
		{
			for (int frame = 0; frame < count; frame++)
				await PersistenceTask.Yield();
		}

#if PERSISTENCE_HAS_UNITASK
		protected static IEnumerator Run(Func<TaskType> body) => TaskType.ToCoroutine(body);
#else
		protected static IEnumerator Run(Func<TaskType> body)
		{
			TaskType task = body();

			while (task.IsCompleted == false)
				yield return null;

			if (task.IsFaulted)
				System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(task.Exception!.InnerExceptions[0]).Throw();
		}
#endif

		protected AutoSaver Create(AutoSaveTriggers triggers, int value = 1, int maxAutosaves = 3, string slot = Slot)
			=> AutoSaver.Create(Manager, Shards(value), Settings(triggers, maxAutosaves, slot));

		/// <summary>The value in the live save, or in one of its versions.</summary>
		protected async System.Threading.Tasks.Task<int> LoadValueAsync(string version = null, string slot = Slot)
		{
			IReadOnlyList<IDataShard> shards = version == null
				? await Manager.LoadAsync(slot)
				: await Manager.LoadVersionAsync(slot, version);

			return ((ProgressShard)shards[0]).value;
		}

		/// <summary>The autosave versions, oldest first.</summary>
		protected async System.Threading.Tasks.Task<List<string>> VersionsAsync()
		{
			var versions = new List<SlotVersionInfo>();
			await Manager.ListVersionsAsync(Slot, versions);

			return versions.Select(static version => version.Name)
				.Where(static name => name.StartsWith("backup_" + AutoSaveSettings.DefaultTag + "-", StringComparison.Ordinal))
				.OrderBy(static name => name, StringComparer.Ordinal)
				.ToList();
		}
	}
}
