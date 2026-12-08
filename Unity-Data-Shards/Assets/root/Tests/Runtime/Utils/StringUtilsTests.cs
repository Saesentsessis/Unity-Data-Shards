using System;
using NUnit.Framework;
using Saesentsessis.Persistence.Utils;
using UnityEngine;

namespace Saesentsessis.Persistence.Tests
{
	/// <summary>
	/// The helpers behind the scripting-define toggles: they edit a project's
	/// semicolon-separated symbol list, so a wrong range removes or keeps the wrong define.
	/// </summary>
	public class StringUtilsTests
	{
		private const string Keyword = "ENABLE_CHECKS";

		private static string Without(string symbols, string keyword)
		{
			var range = StringUtils.RangeOfKeyword(symbols, keyword);
			return range.start < 0 ? symbols : StringUtils.Remove(symbols, range);
		}

		#region RangeOfKeyword

		[TestCase("", TestName = "RangeOfKeyword_EmptySymbols_NotFound")]
		[TestCase("OTHER", TestName = "RangeOfKeyword_ShorterSymbols_NotFound")]
		[TestCase("FIRST;SECOND;THIRD_SYMBOL", TestName = "RangeOfKeyword_Absent_NotFound")]
		[TestCase("ENABLE_CHECKS_EXTRA", TestName = "RangeOfKeyword_PrefixOfALongerSymbol_NotFound")]
		[TestCase("A;ENABLE_CHECKS_EXTRA;B", TestName = "RangeOfKeyword_PrefixOfALongerSymbolInTheMiddle_NotFound")]
		[TestCase("MY_ENABLE_CHECKS", TestName = "RangeOfKeyword_SuffixOfALongerSymbol_NotFound")]
		[TestCase("A;MY_ENABLE_CHECKS;B", TestName = "RangeOfKeyword_SuffixOfALongerSymbolInTheMiddle_NotFound")]
		[TestCase("A;MY_ENABLE_CHECKS", TestName = "RangeOfKeyword_SuffixOfTheLastSymbol_NotFound")]
		public void RangeOfKeyword_NotFound(string symbols)
		{
			var range = StringUtils.RangeOfKeyword(symbols, Keyword);

			Assert.AreEqual(-1, range.start, $"'{Keyword}' is not one of the symbols in '{symbols}'.");
			Assert.AreEqual(0, range.length);
		}

		[TestCase("ENABLE_CHECKS", "")]
		[TestCase("ENABLE_CHECKS;B", "B")]
		[TestCase("A;ENABLE_CHECKS", "A")]
		[TestCase("A;ENABLE_CHECKS;B", "A;B")]
		[TestCase("A;B;ENABLE_CHECKS;C;D", "A;B;C;D")]
		[TestCase("MY_ENABLE_CHECKS;ENABLE_CHECKS", "MY_ENABLE_CHECKS")]
		[TestCase("ENABLE_CHECKS_EXTRA;ENABLE_CHECKS;B", "ENABLE_CHECKS_EXTRA;B")]
		public void RemovingTheKeyword_LeavesAWellFormedList(string symbols, string expected)
		{
			Assert.AreEqual(expected, Without(symbols, Keyword));
		}

		[Test]
		public void RangeOfKeyword_ExactMatch_CoversTheWholeString()
		{
			var range = StringUtils.RangeOfKeyword(Keyword, Keyword);

			Assert.AreEqual(0, range.start);
			Assert.AreEqual(Keyword.Length, range.length);
		}

		[Test]
		public void RangeOfKeyword_IsCaseSensitive()
		{
			Assert.AreEqual(-1, StringUtils.RangeOfKeyword("A;enable_checks;B", Keyword).start);
		}

		#endregion

		#region Join

		[TestCase("", "", "")]
		[TestCase("A", "", "A")]
		[TestCase("", "B", "B")]
		[TestCase("A", "B", "A;B")]
		[TestCase("A;B", "C", "A;B;C")]
		public void Join_SeparatesNonEmptyPartsWithOneSemicolon(string first, string second, string expected)
		{
			Assert.AreEqual(expected, StringUtils.Join(first, second));
		}

		[Test]
		public void Join_ThenRemove_RestoresTheOriginal([Values("", "A", "A;B")] string symbols)
		{
			var joined = StringUtils.Join(symbols, Keyword);

			Assert.AreEqual(symbols, Without(joined, Keyword), "Toggling a define on and off must leave the list as it was.");
		}

		#endregion

		#region Remove

		[Test]
		public void Remove_WholeString_ReturnsEmpty()
		{
			Assert.AreEqual(string.Empty, StringUtils.Remove("ABC", new RangeInt(0, 3)));
		}

		[TestCase(0, 1, "BCDE")]
		[TestCase(1, 3, "AE")]
		[TestCase(4, 1, "ABCD")]
		[TestCase(2, 0, "ABCDE")]
		public void Remove_CutsExactlyTheRange(int start, int length, string expected)
		{
			Assert.AreEqual(expected, StringUtils.Remove("ABCDE", new RangeInt(start, length)));
		}

		[TestCase(-1, 1)]
		[TestCase(3, 3)]
		[TestCase(6, 0)]
		public void Remove_RangeOutsideTheString_Throws(int start, int length)
		{
			Assert.Throws<ArgumentOutOfRangeException>(() => StringUtils.Remove("ABCDE", new RangeInt(start, length)));
		}

		#endregion
	}
}
