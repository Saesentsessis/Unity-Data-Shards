using System;
using System.Buffers;
using System.Collections;
using System.Collections.Generic;
using NUnit.Framework;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Layout;
using Saesentsessis.Persistence.Threading;
using UnityEngine.TestTools;

namespace Saesentsessis.Persistence.Tests
{
	/// <summary>
	/// Where serialization runs. Since 0.7.1 the pipeline asks <see cref="PersistenceTask.HasThreadPool"/> before
	/// hopping to the thread pool (false on WebGL, where the hop never came back); everywhere else a serializer that
	/// supports it must still run off the main thread, and one that doesn't must stay on it.
	/// </summary>
	public class BackgroundSerializationTests
	{
		/// <summary>Passes bytes through and records which thread each call ran on.</summary>
		private sealed class ThreadRecordingSerializer : ISerializer
		{
			public readonly List<bool> SerializedOnMainThread = new();
			public readonly List<bool> DeserializedOnMainThread = new();

			public ThreadRecordingSerializer(bool background) => SupportsBackgroundSerialization = background;

			public bool SupportsBackgroundSerialization { get; }

			public void Serialize(object value, Type type, IBufferWriter<byte> writer)
			{
				lock (SerializedOnMainThread)
					SerializedOnMainThread.Add(PersistenceTask.IsMainThread);

				var id = ((IDataShard)value).Identifier;
				var span = writer.GetSpan(16);
				BitConverter.TryWriteBytes(span, id.GetHashCode());
				writer.Advance(16);
			}

			public object Deserialize(ReadOnlySpan<byte> data, Type type)
			{
				lock (DeserializedOnMainThread)
					DeserializedOnMainThread.Add(PersistenceTask.IsMainThread);

				return new TestShard(Guid.NewGuid(), 0);
			}
		}

		[Test]
		public void HasThreadPool_IsTrueOutsideWebGL() => Assert.IsTrue(PersistenceTask.HasThreadPool);

		[UnityTest]
		public IEnumerator Serialization_RunsWhereTheSerializerAllows([Values(false, true)] bool background) => AsyncTest.Run(async () =>
		{
			var serializer = new ThreadRecordingSerializer(background);
			using var manager = new SaveManager(serializer, new SingleFileSaveLayout(new MemoryStorage()));
			var shards = new List<IDataShard> { new TestShard(Guid.NewGuid(), 1), new TestShard(Guid.NewGuid(), 2) };

			await manager.SaveAsync("thread-slot", shards);
			await manager.LoadAsync("thread-slot");

			CollectionAssert.AreEqual(new[] { !background, !background }, serializer.SerializedOnMainThread,
				background ? "A background serializer must run on the thread pool." : "A main-thread serializer must stay on it.");
			CollectionAssert.AreEqual(new[] { !background, !background }, serializer.DeserializedOnMainThread);
			Assert.IsTrue(PersistenceTask.IsMainThread, "The caller must get control back on the main thread either way.");
		});
	}
}
