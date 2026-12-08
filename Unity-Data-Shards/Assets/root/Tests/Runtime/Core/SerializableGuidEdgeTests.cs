using System;
using System.Collections.Generic;
using NUnit.Framework;
using Saesentsessis.Persistence.Core;

namespace Saesentsessis.Persistence.Tests
{
	public class SerializableGuidEdgeTests
	{
		#region Parsing

		[TestCase(null)]
		[TestCase("")]
		[TestCase(" ")]
		[TestCase("not-a-guid")]
		[TestCase("0123456789abcdef0123456789abcde")]     // 31 hex digits
		[TestCase("0123456789abcdef0123456789abcdef0")]   // 33 hex digits
		[TestCase("0123456789abcdef0123456789abcdeg")]    // not hex
		public void TryParse_InvalidText_ReturnsFalseAndEmpty(string text)
		{
			Assert.IsFalse(SerializableGuid.TryParse(text, out var fromString));
			Assert.AreEqual(SerializableGuid.Empty, fromString, "A failed parse must not leave a half-written id.");

			Assert.IsFalse(SerializableGuid.TryParse(text.AsSpan(), out var fromSpan));
			Assert.AreEqual(SerializableGuid.Empty, fromSpan);
		}

		[Test]
		public void TryParse_AcceptsEveryStandardGuidFormat([Values("N", "D", "B", "P")] string format)
		{
			var guid = Guid.NewGuid();
			var text = guid.ToString(format);

			Assert.IsTrue(SerializableGuid.TryParse(text, out var fromString));
			Assert.IsTrue(SerializableGuid.TryParse(text.AsSpan(), out var fromSpan));
			Assert.AreEqual((SerializableGuid)guid, fromString);
			Assert.AreEqual((SerializableGuid)guid, fromSpan);
		}

		[Test]
		public void TryParse_IsCaseInsensitive()
		{
			var guid = Guid.NewGuid();

			Assert.IsTrue(SerializableGuid.TryParse(guid.ToString("N").ToUpperInvariant(), out var parsed));
			Assert.AreEqual((SerializableGuid)guid, parsed);
		}

		#endregion

		#region Formatting

		[Test]
		public void ToString_IsThirtyTwoLowercaseHexDigits()
		{
			var text = ((SerializableGuid)Guid.NewGuid()).ToString();

			Assert.AreEqual(32, text.Length);

			foreach (var character in text)
				Assert.IsTrue(character is >= '0' and <= '9' or >= 'a' and <= 'f', $"Unexpected '{character}' in {text}.");
		}

		[Test]
		public void TryFormatHex_ExactBuffer_Succeeds()
		{
			SerializableGuid id = Guid.NewGuid();
			Span<char> buffer = stackalloc char[32];

			Assert.IsTrue(id.TryFormatHex(buffer, out var written));
			Assert.AreEqual(32, written);
			Assert.AreEqual(id.ToString(), buffer.ToString());
		}

		[Test]
		public void TryFormatHex_EmptyBuffer_FailsWithoutWriting()
		{
			SerializableGuid id = Guid.NewGuid();

			Assert.IsFalse(id.TryFormatHex(Span<char>.Empty, out var written));
			Assert.AreEqual(0, written);
		}

		#endregion

		#region Identity

		[Test]
		public void Empty_IsDefaultAndGuidEmpty()
		{
			Assert.AreEqual(default(SerializableGuid), SerializableGuid.Empty);
			Assert.IsTrue(SerializableGuid.Empty.Equals(Guid.Empty));
			Assert.AreEqual(Guid.Empty, (Guid)SerializableGuid.Empty);
			Assert.AreEqual(0UL, SerializableGuid.Empty.Head);
			Assert.AreEqual(0UL, SerializableGuid.Empty.Tail);
		}

		[Test]
		public void Equality_AgreesAcrossEveryEntryPoint()
		{
			var guid = Guid.NewGuid();
			SerializableGuid first = guid;
			SerializableGuid second = guid;
			SerializableGuid other = Guid.NewGuid();

			Assert.IsTrue(first == second);
			Assert.IsFalse(first != second);
			Assert.IsTrue(first.Equals(second));
			Assert.IsTrue(first.Equals((object)second));
			Assert.IsTrue(first.Equals(guid));
			Assert.AreEqual(first.GetHashCode(), second.GetHashCode());

			Assert.IsFalse(first == other);
			Assert.IsTrue(first != other);
			Assert.IsFalse(first.Equals(other));
			Assert.IsFalse(first.Equals((object)other));
			Assert.IsFalse(first.Equals((object)guid), "A boxed Guid is a different type, as it is for Guid itself.");
			Assert.IsFalse(first.Equals(null));
		}

		[Test]
		public void HeadAndTail_RebuildTheSameId()
		{
			SerializableGuid id = Guid.NewGuid();

			Assert.AreEqual(id, new SerializableGuid(id.Head, id.Tail));
			Assert.AreNotEqual(id, new SerializableGuid(id.Tail, id.Head), "Head and Tail are not interchangeable.");
		}

		[Test]
		public void WorksAsADictionaryKey()
		{
			var ids = new SerializableGuid[64];
			var map = new Dictionary<SerializableGuid, int>();

			for (var i = 0; i < ids.Length; i++)
			{
				ids[i] = Guid.NewGuid();
				map[ids[i]] = i;
			}

			for (var i = 0; i < ids.Length; i++)
				Assert.AreEqual(i, map[new SerializableGuid(ids[i].Head, ids[i].Tail)]);
		}

		#endregion

		#region Ordering

		[Test]
		public void CompareTo_OrdersByHeadThenTail()
		{
			var low = new SerializableGuid(1, 9);
			var high = new SerializableGuid(2, 0);
			var lowTail = new SerializableGuid(1, 1);

			Assert.Less(low.CompareTo(high), 0, "Head decides first.");
			Assert.Greater(high.CompareTo(low), 0);
			Assert.Less(lowTail.CompareTo(low), 0, "Tail breaks a tie on Head.");
			Assert.AreEqual(0, low.CompareTo(new SerializableGuid(1, 9)));
		}

		[Test]
		public void CompareTo_IsUnsigned()
		{
			var small = new SerializableGuid(1, 0);
			var large = new SerializableGuid(ulong.MaxValue, 0);

			// A signed comparison would put the all-ones head first.
			Assert.Less(small.CompareTo(large), 0);
		}

		[Test]
		public void Sorting_IsStableAcrossRuns()
		{
			var ids = new List<SerializableGuid>();

			for (var i = 0; i < 32; i++)
				ids.Add(Guid.NewGuid());

			var first = new List<SerializableGuid>(ids);
			var second = new List<SerializableGuid>(ids);
			second.Reverse();

			first.Sort();
			second.Sort();

			CollectionAssert.AreEqual(first, second, "The same ids must sort the same way whatever order they arrive in.");
		}

		#endregion
	}
}
