#if PERSISTENCE_HAS_NEWTONSOFT
using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using Newtonsoft.Json;
using NUnit.Framework;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Layout;
using Saesentsessis.Persistence.Serialization;
using Saesentsessis.Persistence.Serialization.Newtonsoft;
using UnityEngine;
using UnityEngine.TestTools;

namespace Saesentsessis.Persistence.Tests
{
	public class NewtonsoftSerializerTests
	{
		private const string Slot = "newtonsoft-slot";

		/// <summary>A shard whose list starts filled, as a field initializer or constructor leaves it.</summary>
		[Serializable]
		public sealed class PrefilledListShard : IDataShard
		{
			[SerializeField] private SerializableGuid id;
			[SerializeField] public List<int> values = new() { 1, 2, 3 };
			[SerializeField] public object note;

			public PrefilledListShard() { }

			public PrefilledListShard(Guid id) => this.id = id;

			public SerializableGuid Identifier => id;
		}

		private static PrefilledListShard RoundTrip(ISerializer serializer, PrefilledListShard shard)
		{
			using var writer = new Saesentsessis.Persistence.Buffers.PooledArrayBufferWriter();
			serializer.Serialize(shard, shard.GetType(), writer);

			return (PrefilledListShard)serializer.Deserialize(writer.WrittenSpan, typeof(PrefilledListShard));
		}

		[Test]
		public void DefaultSettings_ReplaceAPrefilledListInsteadOfAppendingToIt()
		{
			var shard = new PrefilledListShard(Guid.NewGuid()) { values = new List<int> { 7, 8 } };

			var loaded = RoundTrip(new NewtonsoftJsonSerializer(), shard);

			// Newtonsoft's own default reuses the list the constructor filled and appends: 1, 2, 3, 7, 8.
			CollectionAssert.AreEqual(new[] { 7, 8 }, loaded.values);
		}

		[Test]
		public void UnityJsonSerializer_AlsoReplacesAPrefilledList()
		{
			// The same shard through JsonUtility, so the two built-in serializers agree.
			var shard = new PrefilledListShard(Guid.NewGuid()) { values = new List<int> { 7, 8 } };

			var loaded = RoundTrip(new UnityJsonSerializer(), shard);

			CollectionAssert.AreEqual(new[] { 7, 8 }, loaded.values);
		}

		[Test]
		public void DefaultSettings_KeepADateLikeStringAString()
		{
			var shard = new PrefilledListShard(Guid.NewGuid()) { note = "2026-12-09T10:30:00Z" };

			var loaded = RoundTrip(new NewtonsoftJsonSerializer(), shard);

			Assert.IsInstanceOf<string>(loaded.note, "Newtonsoft's default would have parsed it into a DateTime.");
			Assert.AreEqual("2026-12-09T10:30:00Z", loaded.note);
		}

		[Test]
		public void CreateDefaultSettings_ChangesOnlyCreationAndDateHandling()
		{
			var defaults = NewtonsoftJsonSerializer.CreateDefaultSettings();
			var newtonsoft = new JsonSerializerSettings();

			Assert.AreEqual(ObjectCreationHandling.Replace, defaults.ObjectCreationHandling);
			Assert.AreEqual(DateParseHandling.None, defaults.DateParseHandling);
			Assert.AreEqual(newtonsoft.MaxDepth, defaults.MaxDepth, "MaxDepth stays Newtonsoft's own default.");
			Assert.AreNotSame(defaults, NewtonsoftJsonSerializer.CreateDefaultSettings(), "A fresh instance every call.");
		}

		[Test]
		public void SettingsYouPass_KeepTheirOwnCreationHandling()
		{
			// Only null gets the new defaults: Newtonsoft can't tell a value set on purpose from its default,
			// so settings passed in keep Newtonsoft's behaviour, appending included.
			var settings = new JsonSerializerSettings();
			var shard = new PrefilledListShard(Guid.NewGuid()) { values = new List<int> { 7, 8 } };

			var loaded = RoundTrip(new NewtonsoftJsonSerializer(settings), shard);

			Assert.AreEqual(ObjectCreationHandling.Auto, settings.ObjectCreationHandling);
			CollectionAssert.AreEqual(new[] { 1, 2, 3, 7, 8 }, loaded.values);
		}

		[UnityTest]
		public IEnumerator RoundTrip_PreservesShardData() => AsyncTest.Run(async () =>
		{
			var storage = new MemoryStorage();
			using var manager = new SaveManager(new NewtonsoftJsonSerializer(), new SingleFileSaveLayout(storage));

			var store = new ShardStore();
			var id = Guid.NewGuid();
			store.Add(new TestShard(id, 314, "newtonsoft"));

			await manager.SaveAsync(Slot, store);
			var loaded = (await manager.LoadAsync(Slot)).AsShardStore();
			
			Assert.IsTrue(loaded.TryGet<TestShard>(id, out var shard));
			Assert.AreEqual(314, shard.value);
			Assert.AreEqual("newtonsoft", shard.text);
		});

		[Test]
		public void SerializableGuid_SerializesAsHexString()
		{
			var serializer = new NewtonsoftJsonSerializer();
			var id = Guid.NewGuid();
			var shard = new TestShard(id, 1, "x");

			using var writer = new Saesentsessis.Persistence.Buffers.PooledArrayBufferWriter();
			serializer.Serialize(shard, shard.GetType(), writer);
			var json = Encoding.UTF8.GetString(writer.WrittenSpan);

			// The 32-char hex form must appear verbatim in the JSON.
			StringAssert.Contains(((SerializableGuid)id).ToString(), json);
		}

		[Test]
		public void EmitsUtf8DirectlyIncludingSurrogatePairs()
		{
			// This serializer now encodes straight into the arena through a stateful Encoder rather
			// than building a string. Newtonsoft writes a surrogate pair as two separate chars, so a
			// stateless encode would turn each half into U+FFFD — text that survives a round trip is
			// the only proof the encoder state is carried across Write calls.
			const string text = "emoji 🚀 accents äöü 日本語";

			var serializer = new NewtonsoftJsonSerializer();
			var shard = new TestShard(Guid.NewGuid(), 7, text);

			using var writer = new Saesentsessis.Persistence.Buffers.PooledArrayBufferWriter();
			serializer.Serialize(shard, shard.GetType(), writer);

			var json = Encoding.UTF8.GetString(writer.WrittenSpan);

			StringAssert.Contains("🚀", json, "The surrogate pair was split or replaced.");
			StringAssert.Contains("äöü", json);
			StringAssert.Contains("日本語", json);

			var restored = (TestShard)serializer.Deserialize(writer.WrittenSpan, typeof(TestShard));
			Assert.AreEqual(text, restored.text);
		}

		[Test]
		public void RepeatedSerializeReusesTheWriterWithoutLeakingState()
		{
			// The adapter is [ThreadStatic] and reused, so a leftover pending surrogate or a stale
			// destination from the previous call would corrupt the next shard rather than this one.
			var serializer = new NewtonsoftJsonSerializer();

			for (var i = 0; i < 5; i++)
			{
				var shard = new TestShard(Guid.NewGuid(), i, i % 2 == 0 ? "🚀" : "plain");

				using var writer = new Saesentsessis.Persistence.Buffers.PooledArrayBufferWriter();
				serializer.Serialize(shard, shard.GetType(), writer);

				var restored = (TestShard)serializer.Deserialize(writer.WrittenSpan, typeof(TestShard));

				Assert.AreEqual(shard.value, restored.value);
				Assert.AreEqual(shard.text, restored.text, $"Iteration {i} carried state from the previous one.");
			}
		}
	}
}
#endif
