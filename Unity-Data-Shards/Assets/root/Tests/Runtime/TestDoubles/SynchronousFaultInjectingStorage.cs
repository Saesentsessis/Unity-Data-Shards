using System;
using System.Collections.Generic;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Storage;
using Unity.Collections;

namespace Saesentsessis.Persistence.Tests
{
	/// <summary>
	/// <see cref="FaultInjectingStorage"/> with synchronous members (<see cref="ISynchronousStorage"/>) over a
	/// synchronous inner storage: every synchronous operation is logged, failed, torn, lost or refused after a crash
	/// exactly like its asynchronous counterpart (delays apply to the asynchronous members only).
	/// </summary>
	public sealed class SynchronousFaultInjectingStorage : FaultInjectingStorage, ISynchronousStorage
	{
		/// <summary>
		/// Keeping and moving go through <c>StorageKeyOperations</c>' copy-based fallbacks (as over PlayerPrefs), as
		/// logged reads, writes and deletes, instead of the inner storage's own atomic ones.
		/// </summary>
		public bool UseFallbacks;

		private readonly ISynchronousStorage _synchronous;

		public SynchronousFaultInjectingStorage(MemoryStorage inner, bool ownsInner = true) : base(inner, ownsInner)
			=> _synchronous = inner;

		public bool SupportsSynchronous => _synchronous.SupportsSynchronous;

		public bool CanRunOffMainThread => _synchronous.CanRunOffMainThread;

		public StorageReadResult TryRead(string key, Allocator allocator)
		{
			int index = Start(OperationKind.Read, key, -1, out _);

			try
			{
				StorageReadResult result = _synchronous.TryRead(key, allocator);
				Finish(index, OperationOutcome.Completed, result.Found ? result.Data.Length : -1);
				return result;
			}
			catch
			{
				Finish(index, OperationOutcome.Failed);
				throw;
			}
		}

		public void Write(string key, NativeArray<byte> data)
		{
			int index = Start(OperationKind.Write, key, data.Length, out Fault fault);

			switch (fault?.Action)
			{
				case FaultAction.Lose:
					Finish(index, OperationOutcome.Lost);
					return;

				case FaultAction.Tear:
					int kept = Math.Min(fault.KeptBytes, data.Length);
					_synchronous.Write(key, data.GetSubArray(0, kept));
					Finish(index, OperationOutcome.Torn);
					throw new InjectedStorageFaultException(
						$"Torn write: {kept} of {data.Length} bytes of '{key}' stored.", false);

				default:
					Run(index, () => _synchronous.Write(key, data));
					return;
			}
		}

		public bool WriteKeepingPrevious(string key, NativeArray<byte> data, string previousKey)
		{
			if (UseFallbacks)
				return StorageKeyOperations.WriteAfterCopy(this, key, data, previousKey);

			int index = Start(OperationKind.WriteKeepingPrevious, key, data.Length, out _);
			bool kept = false;
			Run(index, () => kept = _synchronous.WriteKeepingPrevious(key, data, previousKey));
			return kept;
		}

		public bool Move(string source, string destination)
		{
			if (UseFallbacks)
				return StorageKeyOperations.MoveByCopy(this, source, destination);

			int index = Start(OperationKind.Move, source, -1, out _);
			bool moved = false;
			Run(index, () => moved = _synchronous.Move(source, destination));
			return moved;
		}

		public void Delete(string key)
		{
			int index = Start(OperationKind.Delete, key, -1, out _);
			Run(index, () => _synchronous.Delete(key));
		}

		public int Populate(IList<StorageKeyInfo> destination)
		{
			int index = Start(OperationKind.List, null, -1, out _);
			int count = 0;
			Run(index, () => count = _synchronous.Populate(destination));
			return count;
		}

		private void Run(int index, Action operation)
		{
			try
			{
				operation();
				Finish(index, OperationOutcome.Completed);
			}
			catch
			{
				Finish(index, OperationOutcome.Failed);
				throw;
			}
		}
	}
}
