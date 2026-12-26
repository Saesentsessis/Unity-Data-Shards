using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using NUnit.Framework;
using Saesentsessis.Persistence.Core;
using UnityEngine;
using UnityEngine.TestTools;

namespace Saesentsessis.Persistence.Samples.Autosave.Tests
{
	/// <summary>One autosave from start to end: its events, failures, cancellation, metadata, and disposal during it.</summary>
	public class SaveFlowTests : AutoSaveTestBase
	{
		[UnityTest]
		public IEnumerator Failed_AStorageError_IsRaisedAndTheNextOneTriesAgain() => Run(async () =>
		{
			Storage.FailWrites = true;
			AutoSaver saver = Create(AutoSaveTriggers.Interval, 4);
			var failures = new List<AutoSaveFailed>();
			saver.Failed += failures.Add;

			AutoSaveRuntime.Tick(Interval);
			await IdleAsync(saver);
			Assert.AreEqual(1, failures.Count);
			Assert.AreEqual(AutoSaveTriggers.Interval, failures[0].Trigger);
			Assert.IsInstanceOf<IOException>(failures[0].Exception);

			Storage.FailWrites = false;
			AutoSaveRuntime.Tick(Interval);
			await IdleAsync(saver);
			Assert.AreEqual(4, await LoadValueAsync());
		});

		[Test]
		public void Failed_AnImmediateSaveFails_IsRaisedOnce()
		{
			Storage.SupportsSynchronous = true;
			Storage.FailWrites = true;
			AutoSaver saver = Create(AutoSaveTriggers.Pause);
			int failed = 0;
			saver.Failed += _ => failed++;

			AutoSaver.NotifyPaused(true);

			Assert.AreEqual(1, failed);
			Assert.IsFalse(saver.IsSaving);
		}

		[UnityTest]
		public IEnumerator SaveNow_AStorageError_RaisesFailedAndThrows() => Run(async () =>
		{
			Storage.FailWrites = true;
			AutoSaver saver = Create(AutoSaveTriggers.None);
			int failed = 0;
			saver.Failed += _ => failed++;

			Assert.IsInstanceOf<IOException>(await CatchAsync(saver, CancellationToken.None));
			Assert.AreEqual(1, failed);
			Assert.IsFalse(saver.IsSaving);
		});

		[UnityTest]
		public IEnumerator SaveNow_Cancelled_ThrowsAndRaisesNothing() => Run(async () =>
		{
			Storage.Hold = true;
			AutoSaver saver = Create(AutoSaveTriggers.None);
			int raised = 0;
			saver.Failed += _ => raised++;
			saver.Completed += _ => raised++;
			using var cancellation = new CancellationTokenSource();

			System.Threading.Tasks.Task<Exception> save = CatchAsync(saver, cancellation.Token);
			await FramesAsync(2);
			cancellation.Cancel();

			Assert.IsInstanceOf<OperationCanceledException>(await save);
			Assert.AreEqual(0, raised);
			Assert.IsFalse(saver.IsSaving);
		});

		[UnityTest]
		public IEnumerator SaveNow_DuringAnAutosave_RunsAfterIt() => Run(async () =>
		{
			Storage.Hold = true;
			AutoSaver saver = Create(AutoSaveTriggers.Interval);
			var triggers = new List<AutoSaveTriggers>();
			saver.Completed += result => triggers.Add(result.Trigger);

			AutoSaveRuntime.Tick(Interval);
			System.Threading.Tasks.Task<Exception> save = CatchAsync(saver, CancellationToken.None);
			await FramesAsync(2);
			Assert.AreEqual(0, triggers.Count);
			Storage.Hold = false;

			Assert.IsNull(await save);
			CollectionAssert.AreEqual(new[] { AutoSaveTriggers.Interval, AutoSaveTriggers.None }, triggers);
		});

		[UnityTest]
		public IEnumerator Completed_AHandlerThrows_LogsItAndTheSaveStands() => Run(async () =>
		{
			AutoSaver saver = Create(AutoSaveTriggers.None, 6);
			int failed = 0;
			saver.Completed += _ => throw new InvalidOperationException("a broken handler");
			saver.Failed += _ => failed++;

			LogAssert.Expect(LogType.Exception, "InvalidOperationException: a broken handler");
			await saver.SaveNowAsync();

			Assert.AreEqual(0, failed);
			Assert.AreEqual(6, await LoadValueAsync());
		});

		[UnityTest]
		public IEnumerator Completed_AHandlerDisposesTheSaver_EndsQuietly() => Run(async () =>
		{
			AutoSaver saver = Create(AutoSaveTriggers.None);
			saver.Completed += static result => result.Saver.Dispose();

			await saver.SaveNowAsync();

			Assert.IsFalse(saver.IsValid);
		});

		[UnityTest]
		public IEnumerator Dispose_DuringAnAutosave_FinishesItWithoutEvents() => Run(async () =>
		{
			Storage.Hold = true;
			var saver = AutoSaver.Create(Manager, Shards(8), Settings(AutoSaveTriggers.Interval),
				static (_, destination) => destination.Write(Encoding.UTF8.GetBytes("chapter 8")));
			int raised = 0;
			saver.Completed += _ => raised++;

			AutoSaveRuntime.Tick(Interval);
			await FramesAsync(2);
			saver.Dispose();
			OverwritePooledMemory();
			Storage.Hold = false;
			await FramesAsync(10);

			Assert.AreEqual(0, raised);
			Assert.AreEqual(8, await LoadValueAsync());
			Assert.AreEqual("chapter 8", await ReadMetadataAsync(), "the buffer stayed until the save had read it");
		});

		[UnityTest]
		public IEnumerator MetadataWriter_EachAutosave_WritesItsFile([Values] bool immediate) => Run(async () =>
		{
			Storage.SupportsSynchronous = immediate;
			AutoSaver saver = AutoSaver.Create(Manager, Shards(1), Settings(AutoSaveTriggers.Pause, 2),
				static (_, destination) => destination.Write(Encoding.UTF8.GetBytes("chapter 3")));

			AutoSaver.NotifyPaused(true);
			await IdleAsync(saver);

			Assert.AreEqual("chapter 3", await ReadMetadataAsync());
		});

		// Whoever rents next writes over a buffer that went back to the pool too early.
		private static void OverwritePooledMemory()
		{
			var rented = new byte[8][];

			for (int i = 0; i < rented.Length; i++)
			{
				rented[i] = ArrayPool<byte>.Shared.Rent(1024);
				Array.Fill(rented[i], (byte)0xEE);
			}

			foreach (byte[] array in rented)
				ArrayPool<byte>.Shared.Return(array);
		}

		private static async System.Threading.Tasks.Task<Exception> CatchAsync(AutoSaver saver, CancellationToken cancellation)
		{
			try
			{
				await saver.SaveNowAsync(cancellation);
				return null;
			}
			catch (Exception exception)
			{
				return exception;
			}
		}

		private async System.Threading.Tasks.Task<string> ReadMetadataAsync()
		{
			using SlotMetadata metadata = await Manager.ReadMetadataAsync(Slot);
			Assert.AreEqual(SlotMetadataState.Matches, metadata.State);
			return Encoding.UTF8.GetString(metadata.Data.ToArray());
		}
	}
}
