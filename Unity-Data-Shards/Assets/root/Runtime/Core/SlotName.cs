using System;
using Saesentsessis.Persistence.Layout;

namespace Saesentsessis.Persistence.Core
{
	/// <summary>
	/// Turns a name a player typed into a slot name every storage accepts, and back.
	/// </summary>
	/// <remarks>
	/// <para>
	/// A slot made here holds only <c>a-z</c>, <c>0-9</c>, <c>-</c> and <c>_</c>, so it means the same on every
	/// platform and storage. Nothing is dropped or replaced: two different names never share a slot, letter case
	/// included, and <see cref="TryGetName"/> returns the name. Only white space around the name is trimmed.
	/// </para>
	/// <para>
	/// The encoding is part of the save format and doesn't change: lower-case ASCII letters, digits and <c>-</c>
	/// stand for themselves, <c>__</c> is a space, <c>_a</c> is a capital <c>A</c>, and any other character is
	/// <c>_</c>, a digit <c>n</c> from 2 to 4 and its code point in <c>n</c> base-36 digits. A result that means
	/// something else to a file system or a layout (<c>con</c>, <c>old</c>, a shard file's name) has its first
	/// character written as a code point too.
	/// </para>
	/// <para>
	/// A slot made here has no <c>'/'</c>, so it may follow a prefix of your own: <c>"saves/" + slot</c>.
	/// </para>
	/// </remarks>
	public static class SlotName
	{
		/// <summary>
		/// Longest slot in characters. Leaves room for a layout's file names under it, within Windows' 260-character
		/// paths and Cloud Save's 255-character keys.
		/// </summary>
		public const int MaxLength = 128;

		/// <summary>
		/// A name of up to this many <c>char</c>s is never <see cref="SlotNameError.TooLong"/>, whatever its script:
		/// a limit for the text field. Latin, Greek and Cyrillic names always fit up to 32.
		/// </summary>
		public const int SafeNameLength = 21;

		private const char Escape = '_';
		private const int Radix = 36;
		private const int MinCodeDigits = 2;
		private const int MaxCodeDigits = 4;

		// Escape, digit count, digits.
		private const int MaxTokenLength = 2 + MaxCodeDigits;

		/// <summary>Creates the slot for <paramref name="name"/>; false when it can't be one.</summary>
		/// <param name="name">What the player typed. A null string counts as empty.</param>
		/// <param name="slot">The slot, or null.</param>
		public static bool TryCreate(ReadOnlySpan<char> name, out string slot) => TryCreate(name, out slot, out _);

		/// <inheritdoc cref="TryCreate(ReadOnlySpan{char}, out string)"/>
		/// <param name="error">Why the name was refused, for a message to the player.</param>
		public static bool TryCreate(ReadOnlySpan<char> name, out string slot, out SlotNameError error)
		{
			Span<char> buffer = stackalloc char[MaxLength];
			error = Encode(name, buffer, out int length);
			slot = error == SlotNameError.None ? new string(buffer[..length]) : null;

			return error == SlotNameError.None;
		}

		/// <summary>
		/// The name <paramref name="slot"/> was made from, without a prefix put before it. False for a slot
		/// <see cref="TryCreate(ReadOnlySpan{char}, out string)"/> wouldn't have made: show the slot itself then.
		/// </summary>
		public static bool TryGetName(ReadOnlySpan<char> slot, out string name)
		{
			name = null;

			if (slot.IsEmpty || slot.Length > MaxLength)
				return false;

			// Decoding never makes text longer.
			Span<char> decoded = stackalloc char[MaxLength];

			if (Decode(slot, decoded, out int length) == false)
				return false;

			// One name, one slot: "_22p" also decodes to "a", but the slot of "a" is "a".
			Span<char> encoded = stackalloc char[MaxLength];

			if (Encode(decoded[..length], encoded, out int encodedLength) != SlotNameError.None
				|| slot.SequenceEqual(encoded[..encodedLength]) == false)
				return false;

			name = new string(decoded[..length]);
			return true;
		}

		private static SlotNameError Encode(ReadOnlySpan<char> name, Span<char> slot, out int length)
		{
			length = 0;
			name = name.Trim();

			if (name.IsEmpty)
				return SlotNameError.Empty;

			Span<char> token = stackalloc char[MaxTokenLength];

			for (var i = 0; i < name.Length; i++)
			{
				int codePoint = name[i];

				if (char.IsSurrogate(name[i]))
				{
					if (i + 1 == name.Length || char.IsSurrogatePair(name[i], name[i + 1]) == false)
						return SlotNameError.InvalidCharacter;

					codePoint = char.ConvertToUtf32(name[i], name[++i]);
				}
				else if (char.IsControl(name[i]))
					return SlotNameError.InvalidCharacter;

				int tokenLength = WriteToken(codePoint, token);

				if (length + tokenLength > MaxLength)
					return SlotNameError.TooLong;

				token[..tokenLength].CopyTo(slot[length..]);
				length += tokenLength;
			}

			if (IsReserved(slot[..length]))
				length = EscapeFirst(slot, length);

			return SlotNameError.None;
		}

		private static int WriteToken(int codePoint, Span<char> token)
		{
			if (IsPlain(codePoint))
			{
				token[0] = (char)codePoint;
				return 1;
			}

			if (codePoint == ' ' || codePoint >= 'A' && codePoint <= 'Z')
			{
				token[0] = Escape;
				token[1] = codePoint == ' ' ? Escape : (char)(codePoint - 'A' + 'a');
				return 2;
			}

			return WriteCodePoint(codePoint, token);
		}

		private static int WriteCodePoint(int codePoint, Span<char> token)
		{
			int digits = MinCodeDigits;

			for (int limit = Radix * Radix; codePoint >= limit; limit *= Radix)
				digits++;

			token[0] = Escape;
			token[1] = (char)('0' + digits);

			for (int i = digits + 1; i > 1; i--)
			{
				int digit = codePoint % Radix;
				token[i] = (char)(digit < 10 ? '0' + digit : 'a' + digit - 10);
				codePoint /= Radix;
			}

			return digits + 2;
		}

		// Every reserved name is short and starts with a letter or a digit, so this always fits.
		private static int EscapeFirst(Span<char> slot, int length)
		{
			Span<char> token = stackalloc char[MaxTokenLength];
			int tokenLength = WriteCodePoint(slot[0], token);

			slot[1..length].CopyTo(slot[tokenLength..]);
			token[..tokenLength].CopyTo(slot);

			return length + tokenLength - 1;
		}

		private static bool Decode(ReadOnlySpan<char> slot, Span<char> name, out int length)
		{
			length = 0;

			for (var i = 0; i < slot.Length; i++)
			{
				if (slot[i] != Escape)
				{
					if (IsPlain(slot[i]) == false)
						return false;

					name[length++] = slot[i];
					continue;
				}

				if (++i == slot.Length)
					return false;

				char kind = slot[i];

				if (kind == Escape)
					name[length++] = ' ';
				else if (kind >= 'a' && kind <= 'z')
					name[length++] = (char)(kind - 'a' + 'A');
				else
				{
					int digits = kind - '0';

					if (digits < MinCodeDigits || digits > MaxCodeDigits || i + digits >= slot.Length
						|| TryReadCodePoint(slot.Slice(i + 1, digits), out int codePoint) == false)
						return false;

					i += digits;
					length += WriteUtf16(codePoint, name[length..]);
				}
			}

			return true;
		}

		private static bool TryReadCodePoint(ReadOnlySpan<char> digits, out int codePoint)
		{
			codePoint = 0;

			foreach (char c in digits)
			{
				if (IsPlain(c) == false || c == '-')
					return false;

				codePoint = codePoint * Radix + (c <= '9' ? c - '0' : c - 'a' + 10);
			}

			return codePoint <= 0x10FFFF && (codePoint < 0xD800 || codePoint > 0xDFFF);
		}

		private static int WriteUtf16(int codePoint, Span<char> text)
		{
			if (codePoint <= char.MaxValue)
			{
				text[0] = (char)codePoint;
				return 1;
			}

			codePoint -= 0x10000;
			text[0] = (char)(0xD800 + (codePoint >> 10));
			text[1] = (char)(0xDC00 + (codePoint & 0x3FF));
			return 2;
		}

		private static bool IsPlain(int c) => c >= 'a' && c <= 'z' || c >= '0' && c <= '9' || c == '-';

		private static bool IsReserved(ReadOnlySpan<char> slot)
			=> IsWindowsDevice(slot) || SlotVersionNames.IsReservedSegment(slot)
				|| MultiFileSaveLayout.IsShardSegment(slot);

		// Windows opens the device for these names in any folder and with any extension: "con.save" isn't a file.
		private static bool IsWindowsDevice(ReadOnlySpan<char> slot)
		{
			if (slot.Length == 4 && slot[3] >= '0' && slot[3] <= '9')
				return slot.StartsWith("com") || slot.StartsWith("lpt");

			return slot.SequenceEqual("con") || slot.SequenceEqual("prn") || slot.SequenceEqual("aux")
				|| slot.SequenceEqual("nul");
		}
	}
}
