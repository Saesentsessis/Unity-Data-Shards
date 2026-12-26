using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using Saesentsessis.Persistence.Core;
using Unity.Collections;
#if PERSISTENCE_HAS_UNITASK
using TaskType = Cysharp.Threading.Tasks.UniTask;
using BoolTask = Cysharp.Threading.Tasks.UniTask<bool>;
using IntTask = Cysharp.Threading.Tasks.UniTask<int>;
using StorageReadTask = Cysharp.Threading.Tasks.UniTask<Saesentsessis.Persistence.Core.StorageReadResult>;
#else
using TaskType = System.Threading.Tasks.Task;
using BoolTask = System.Threading.Tasks.Task<bool>;
using IntTask = System.Threading.Tasks.Task<int>;
using StorageReadTask = System.Threading.Tasks.Task<Saesentsessis.Persistence.Core.StorageReadResult>;
#endif

namespace Saesentsessis.Persistence.Tests
{
	/// <summary>
	/// A storage decorator that records every operation in order (<see cref="Log"/>) and injects faults:
	/// a failing operation, a torn write (only the first bytes reach the inner storage), a lost write
	/// (reported as done, never stored), a delay, and a crash after N operations, which refuses
	/// everything after it until <see cref="Recover"/> (the process restarting).
	/// </summary>
	/// <remarks>
	/// Occurrences count per operation kind from 1 and include operations a fault already hit. Every
	/// operation is logged when it starts and its outcome filled in when it ends, so the log keeps
	/// start order. Owns and disposes the inner storage unless told otherwise.
	/// </remarks>
	public class FaultInjectingStorage : IStorage, IListableStorage
	{
		private const int KindCount = 8;

		public readonly List<Operation> Log = new();

		private readonly IStorage _inner;
		private readonly bool _ownsInner;
		private readonly List<Fault> _faults = new();
		private readonly int[] _occurrences = new int[KindCount];
		private readonly int[] _delays = new int[KindCount];

		private int _operationsBeforeCrash = -1;

		public FaultInjectingStorage(IStorage inner, bool ownsInner = true)
		{
			_inner = inner ?? throw new ArgumentNullException(nameof(inner));
			_ownsInner = ownsInner;
		}

		public IStorage Inner => _inner;

		/// <summary>True once <see cref="CrashAfter"/> ran out; cleared by <see cref="Recover"/>.</summary>
		public bool HasCrashed { get; private set; }

		/// <summary>The <paramref name="occurrence"/>th operation of <paramref name="kind"/> throws before reaching the inner storage.</summary>
		public FaultInjectingStorage FailOn(OperationKind kind, int occurrence = 1)
		{
			_faults.Add(new Fault(FaultAction.Fail, kind, occurrence, null, 0));
			return this;
		}

		/// <summary>Every operation <paramref name="match"/> accepts throws before reaching the inner storage.</summary>
		public FaultInjectingStorage FailWhen(Func<OperationKind, string, bool> match)
		{
			_faults.Add(new Fault(FaultAction.Fail, null, 0, match ?? throw new ArgumentNullException(nameof(match)), 0));
			return this;
		}

		/// <summary>The <paramref name="occurrence"/>th write stores only its first <paramref name="keptBytes"/> bytes, then throws.</summary>
		public FaultInjectingStorage TearWrite(int occurrence, int keptBytes)
		{
			_faults.Add(new Fault(FaultAction.Tear, OperationKind.Write, occurrence, null, keptBytes));
			return this;
		}

		/// <summary>The <paramref name="occurrence"/>th write reports success and stores nothing.</summary>
		public FaultInjectingStorage LoseWrite(int occurrence)
		{
			_faults.Add(new Fault(FaultAction.Lose, OperationKind.Write, occurrence, null, 0));
			return this;
		}

		/// <summary>Every operation of <paramref name="kind"/> waits <paramref name="milliseconds"/> before it runs.</summary>
		public FaultInjectingStorage Delay(OperationKind kind, int milliseconds)
		{
			_delays[(int)kind] = milliseconds;
			return this;
		}

		/// <summary>
		/// The next <paramref name="operations"/> operations run; every one after them throws (with
		/// <see cref="InjectedStorageFaultException.IsCrash"/>) until <see cref="Recover"/>.
		/// </summary>
		public FaultInjectingStorage CrashAfter(int operations)
		{
			if (operations < 0)
				throw new ArgumentOutOfRangeException(nameof(operations));

			_operationsBeforeCrash = operations;
			return this;
		}

		/// <summary>The process "restarts": the crash and every fault and delay are cleared. The log stays.</summary>
		public void Recover()
		{
			HasCrashed = false;
			_operationsBeforeCrash = -1;
			_faults.Clear();
			Array.Clear(_delays, 0, _delays.Length);
		}

		/// <summary>One line per logged operation, for assertion messages.</summary>
		public string DescribeLog()
		{
			var builder = new StringBuilder();
			for (var i = 0; i < Log.Count; i++)
				builder.Append(i).Append(": ").Append(Log[i]).Append('\n');

			return builder.ToString();
		}

		private protected int Start(OperationKind kind, string key, int length, out Fault fault)
		{
			var occurrence = ++_occurrences[(int)kind];
			var index = Log.Count;
			Log.Add(new Operation(kind, key, length, OperationOutcome.Running));
			fault = null;

			if (HasCrashed == false && _operationsBeforeCrash == 0)
				HasCrashed = true;

			if (HasCrashed)
			{
				Finish(index, OperationOutcome.Refused);
				throw new InjectedStorageFaultException($"Storage crashed; refused {kind} '{key}'.", true);
			}

			if (_operationsBeforeCrash > 0)
				_operationsBeforeCrash--;

			foreach (var candidate in _faults)
			{
				if (candidate.Matches(kind, key, occurrence) == false)
					continue;

				fault = candidate;
				break;
			}

			if (fault is { Action: FaultAction.Fail })
			{
				Finish(index, OperationOutcome.Failed);
				throw new InjectedStorageFaultException($"Injected failure on {kind} #{occurrence} '{key}'.", false);
			}

			return index;
		}

		private protected void Finish(int index, OperationOutcome outcome, int length = -2)
		{
			var operation = Log[index];
			Log[index] = new Operation(operation.Kind, operation.Key, length == -2 ? operation.Length : length, outcome);
		}

		private protected async TaskType DelayAsync(OperationKind kind, CancellationToken cancellation)
		{
			var milliseconds = _delays[(int)kind];
			if (milliseconds > 0)
				await System.Threading.Tasks.Task.Delay(milliseconds, cancellation);
		}

		public async StorageReadTask TryReadAsync(string key, Allocator allocator, CancellationToken cancellation = default)
		{
			var index = Start(OperationKind.Read, key, -1, out _);
			try
			{
				await DelayAsync(OperationKind.Read, cancellation);
				var result = await _inner.TryReadAsync(key, allocator, cancellation);
				Finish(index, OperationOutcome.Completed, result.Found ? result.Data.Length : -1);
				return result;
			}
			catch
			{
				Finish(index, OperationOutcome.Failed);
				throw;
			}
		}

		public async TaskType WriteAsync(string key, NativeArray<byte> data, CancellationToken cancellation = default)
		{
			var index = Start(OperationKind.Write, key, data.Length, out var fault);
			try
			{
				await DelayAsync(OperationKind.Write, cancellation);

				switch (fault?.Action)
				{
					case FaultAction.Lose:
						Finish(index, OperationOutcome.Lost);
						return;

					case FaultAction.Tear:
						var kept = Math.Min(fault.KeptBytes, data.Length);
						await _inner.WriteAsync(key, data.GetSubArray(0, kept), cancellation);
						Finish(index, OperationOutcome.Torn);
						throw new InjectedStorageFaultException($"Torn write: {kept} of {data.Length} bytes of '{key}' stored.", false);

					default:
						await _inner.WriteAsync(key, data, cancellation);
						Finish(index, OperationOutcome.Completed);
						return;
				}
			}
			catch (InjectedStorageFaultException)
			{
				throw;
			}
			catch
			{
				Finish(index, OperationOutcome.Failed);
				throw;
			}
		}

		public async BoolTask ExistsAsync(string key, CancellationToken cancellation = default)
		{
			var index = Start(OperationKind.Exists, key, -1, out _);
			try
			{
				await DelayAsync(OperationKind.Exists, cancellation);
				var exists = await _inner.ExistsAsync(key, cancellation);
				Finish(index, OperationOutcome.Completed);
				return exists;
			}
			catch
			{
				Finish(index, OperationOutcome.Failed);
				throw;
			}
		}

		public async TaskType DeleteAsync(string key, CancellationToken cancellation = default)
		{
			var index = Start(OperationKind.Delete, key, -1, out _);
			try
			{
				await DelayAsync(OperationKind.Delete, cancellation);
				await _inner.DeleteAsync(key, cancellation);
				Finish(index, OperationOutcome.Completed);
			}
			catch
			{
				Finish(index, OperationOutcome.Failed);
				throw;
			}
		}

		/// <summary>Passes through to the inner storage; throws <see cref="NotSupportedException"/> when it can't list.</summary>
		public async IntTask PopulateAsync(IList<StorageKeyInfo> destination, CancellationToken cancellation = default)
		{
			var index = Start(OperationKind.List, null, -1, out _);
			try
			{
				if ((_inner is IListableStorage listable) == false)
					throw new NotSupportedException($"{_inner.GetType().Name} can't list its keys.");

				await DelayAsync(OperationKind.List, cancellation);
				var count = await listable.PopulateAsync(destination, cancellation);
				Finish(index, OperationOutcome.Completed, count);
				return count;
			}
			catch
			{
				Finish(index, OperationOutcome.Failed);
				throw;
			}
		}

		public void Dispose()
		{
			if (_ownsInner)
				_inner.Dispose();
		}

		public enum OperationKind
		{
			Read = 0,
			Write = 1,
			Exists = 2,
			Delete = 3,
			List = 4,

			/// <summary><see cref="MovableFaultInjectingStorage"/> only.</summary>
			Move = 5,
			Copy = 6,
			WriteKeepingPrevious = 7,
		}

		public enum OperationOutcome
		{
			Running = 0,
			Completed = 1,
			Failed = 2,
			Torn = 3,
			Lost = 4,
			Refused = 5,
		}

		/// <summary>One logged operation. <see cref="Length"/>: bytes written or read, keys listed, or -1.</summary>
		public readonly struct Operation
		{
			public readonly OperationKind Kind;
			public readonly string Key;
			public readonly int Length;
			public readonly OperationOutcome Outcome;

			public Operation(OperationKind kind, string key, int length, OperationOutcome outcome)
			{
				Kind = kind;
				Key = key;
				Length = length;
				Outcome = outcome;
			}

			public override string ToString()
				=> $"{Kind} {Key ?? "(all)"}{(Length >= 0 ? $" [{Length}]" : string.Empty)} {Outcome}";
		}

		private protected enum FaultAction
		{
			Fail = 0,
			Tear = 1,
			Lose = 2,
		}

		private protected sealed class Fault
		{
			private readonly OperationKind? _kind;
			private readonly int _occurrence;
			private readonly Func<OperationKind, string, bool> _match;

			public Fault(FaultAction action, OperationKind? kind, int occurrence, Func<OperationKind, string, bool> match, int keptBytes)
			{
				Action = action;
				_kind = kind;
				_occurrence = occurrence;
				_match = match;
				KeptBytes = keptBytes;
			}

			public FaultAction Action { get; }
			public int KeptBytes { get; }

			public bool Matches(OperationKind kind, string key, int occurrence)
			{
				if (_match != null)
					return _match(kind, key);

				return _kind == kind && _occurrence == occurrence;
			}
		}
	}
}
