using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Text;
using NUnit.Framework;
using Saesentsessis.Persistence.Storage;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.TestTools;

namespace Saesentsessis.Persistence.Tests
{
	/// <summary>
	/// Measures the managed allocations of <see cref="FileStorage"/>'s file calls on this runtime: whether
	/// <c>FileStream.Write(ReadOnlySpan)</c> / <c>Read(Span)</c> copy through a pooled array of the data's size
	/// (the base <c>Stream</c> fallback), and whether that allocates above the shared pool's largest bucket.
	/// Explicit: run it by name; it logs a table and asserts nothing.
	/// </summary>
	[Explicit("Benchmark: run by name; logs managed allocations per call.")]
	public class FileStreamAllocationBenchmark
	{
		private const int Warmup = 3;
		private const int Iterations = 10;
		private const int Chunk = 81920;

		private static readonly int[] Sizes = { 16 * 1024, 256 * 1024, 1024 * 1024, 1024 * 1024 + 1, 2 * 1024 * 1024, 8 * 1024 * 1024 };

		private string _directory;

		[SetUp]
		public void SetUp()
		{
			_directory = Path.Combine(Path.GetTempPath(), "uds-alloc-" + Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(_directory);
		}

		[TearDown]
		public void TearDown()
		{
			if (Directory.Exists(_directory))
				Directory.Delete(_directory, true);
		}

		// GC.GetAllocatedBytesForCurrentThread reports nothing on Unity's Mono, so allocations are read from the
		// profiler's per-frame counter: each measurement runs alone in one frame, and the counter is read the frame after.
		[UnityTest]
		public IEnumerator FileCalls_ManagedAllocationsPerCall()
		{
			using var recorder = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
			var report = new StringBuilder();
			report.AppendLine($"[AllocBenchmark] runtime={RuntimeName()} backend={Backend()} recorder valid={recorder.Valid}");
			report.AppendLine("[AllocBenchmark] bytes allocated per call (after warm-up), by payload size:");
			report.AppendLine("[AllocBenchmark] size | WriteAndFlush(span) | ReadFile(span) | Write(byte[]) | Read(byte[]) | chunked span write | chunked span read | ArrayPool.Rent(size) | new byte[4096] (control)");

			foreach (var size in Sizes)
			{
				var path = Path.Combine(_directory, $"f{size}.bin");
				var native = new NativeArray<byte>(size, Allocator.Persistent);
				var managed = new byte[size];
				var row = new List<long>();

				try
				{
					Fill(native);
					SystemFileOperations.Instance.WriteAndFlush(path, AsReadOnlySpan(native));

					var calls = new Action[]
					{
						() => SystemFileOperations.Instance.WriteAndFlush(path, AsReadOnlySpan(native)),
						() => SystemFileOperations.ReadFile(path, AsSpan(native)),
						() => WriteArray(path, managed),
						() => ReadArray(path, managed),
						() => WriteChunked(path, AsReadOnlySpan(native)),
						() => ReadChunked(path, AsSpan(native)),
						() => ArrayPool<byte>.Shared.Return(ArrayPool<byte>.Shared.Rent(size)),
						() => GC.KeepAlive(new byte[4096]),
					};

					foreach (var call in calls)
					{
						for (var i = 0; i < Warmup; i++)
							call();

						yield return null;

						for (var i = 0; i < Iterations; i++)
							call();

						yield return null;
						row.Add(recorder.LastValue / Iterations);
					}
				}
				finally
				{
					native.Dispose();
				}

				report.Append($"[AllocBenchmark] {size,9}");

				foreach (var bytes in row)
					report.Append($" | {bytes,10}");

				report.AppendLine();
			}

			Debug.Log(report.ToString());
		}

		// Each file-system call FileStorage makes, alone, to attribute the per-file cost of a FileStorage write or read.
		[UnityTest]
		public IEnumerator FileOperations_AllocationBreakdown()
		{
			using var recorder = ProfilerRecorder.StartNew(ProfilerCategory.Memory, "GC Allocated In Frame");
			const int Size = 16 * 1024;
			var path = Path.Combine(_directory, "present.save");
			var moved = Path.Combine(_directory, "moved.save");
			var missing = Path.Combine(_directory, "missing.save");
			var native = new NativeArray<byte>(Size, Allocator.Persistent);
			var storage = new FileStorage(_directory);
			Fill(native);
			SystemFileOperations.Instance.WriteAndFlush(path, AsReadOnlySpan(native));

			var calls = new (string Name, Action Call)[]
			{
				("new byte[4096] (control)", () => GC.KeepAlive(new byte[4096])),
				("Path.GetFullPath", () => GC.KeepAlive(Path.GetFullPath(path))),
				("Path.GetDirectoryName", () => GC.KeepAlive(Path.GetDirectoryName(path))),
				("File.Exists (present)", () => File.Exists(path)),
				("File.Exists (missing)", () => File.Exists(missing)),
				("Directory.Exists", () => Directory.Exists(_directory)),
				("FileInfo.Length", () => GC.KeepAlive(new FileInfo(path).Length)),
				("File.Delete (missing)", () => File.Delete(missing)),
				("File.Move, twice", () => { File.Move(path, moved); File.Move(moved, path); }),
				("FileStream Create + Dispose", () => new FileStream(missing, FileMode.Create, FileAccess.Write, FileShare.None, 1).Dispose()),
				("FileStream Create + Write 16 KB + Dispose", () => WriteNoFlush(missing, AsReadOnlySpan(native))),
				("FileStream Create + Write + Flush(true) + Dispose", () => SystemFileOperations.Instance.WriteAndFlush(missing, AsReadOnlySpan(native))),
				("FileStream Open + Read 16 KB + Dispose", () => SystemFileOperations.ReadFile(path, AsSpan(native))),
				("FileStorage.Write (sync, tmp/bak sequence)", () => storage.Write("k", native)),
				("FileStorage.TryRead (sync)", () => storage.TryRead("k", Allocator.Persistent).Dispose()),
			};

			var report = new StringBuilder();
			report.AppendLine($"[AllocBreakdown] backend={Backend()} recorder valid={recorder.Valid}; bytes per call after warm-up:");

			try
			{
				foreach (var (name, call) in calls)
				{
					for (var i = 0; i < Warmup; i++)
						call();

					yield return null;

					for (var i = 0; i < Iterations; i++)
						call();

					yield return null;
					report.AppendLine($"[AllocBreakdown] {recorder.LastValue / Iterations,8} | {name}");
				}
			}
			finally
			{
				native.Dispose();
				storage.Dispose();
			}

			Debug.Log(report.ToString());
		}

		private static void WriteNoFlush(string path, ReadOnlySpan<byte> data)
		{
			using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 1);
			stream.Write(data);
		}

		private static unsafe void Fill(NativeArray<byte> data) => new Span<byte>(data.GetUnsafePtr(), data.Length).Fill(0x5A);

		private static unsafe Span<byte> AsSpan(NativeArray<byte> data) => new(data.GetUnsafePtr(), data.Length);

		private static unsafe ReadOnlySpan<byte> AsReadOnlySpan(NativeArray<byte> data) => new(data.GetUnsafeReadOnlyPtr(), data.Length);

		private static void WriteArray(string path, byte[] data)
		{
			using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 1);
			stream.Write(data, 0, data.Length);
			stream.Flush(flushToDisk: true);
		}

		private static void ReadArray(string path, byte[] data)
		{
			using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1);
			var offset = 0;

			while (offset < data.Length)
				offset += stream.Read(data, offset, data.Length - offset);
		}

		private static void WriteChunked(string path, ReadOnlySpan<byte> data)
		{
			using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 1);

			while (data.IsEmpty == false)
			{
				var length = Math.Min(Chunk, data.Length);
				stream.Write(data[..length]);
				data = data[length..];
			}

			stream.Flush(flushToDisk: true);
		}

		private static void ReadChunked(string path, Span<byte> data)
		{
			using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1);

			while (data.IsEmpty == false)
				data = data[stream.Read(data[..Math.Min(Chunk, data.Length)])..];
		}

		private static string RuntimeName() => Type.GetType("Mono.Runtime") != null ? "Mono" : "other";

		private static string Backend()
		{
#if ENABLE_IL2CPP
			return "IL2CPP";
#else
			return "Mono";
#endif
		}
	}
}
