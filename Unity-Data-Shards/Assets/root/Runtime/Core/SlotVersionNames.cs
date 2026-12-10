using System;

namespace Saesentsessis.Persistence.Core
{
	/// <summary>
	/// Names of a slot's kept versions (see <see cref="IVersionedSaveLayout"/>) and the rules that keep
	/// them apart from slot names.
	/// </summary>
	/// <remarks>
	/// <para>
	/// A version lives under the key <c>slot/&lt;version&gt;</c>, and a version name is one of two
	/// shapes:
	/// </para>
	/// <list type="bullet">
	/// <item><see cref="Previous"/>, <c>old</c>: the save the slot held before its last save, kept by
	/// a save that asks for it.</item>
	/// <item><c>backup_&lt;tag&gt;-&lt;yyyyMMdd-HHmmss&gt;</c> (<see cref="Backup"/>): a backup, with a
	/// tag of 1 to <see cref="MaxTagLength"/> ASCII letters and digits that says what made it
	/// (<c>auto</c>, <c>manual</c>...) and a UTC timestamp, so a listing sorts and dates backups
	/// without reading them.</item>
	/// </list>
	/// <para>
	/// A save's optional metadata file (<see cref="MetadataKey"/>) sits beside it under
	/// <c>slot/meta</c>, or <c>slot/meta_&lt;version&gt;</c> for a version.
	/// </para>
	/// <para>
	/// <b>Reserved slot names.</b> Slot names may nest with <c>'/'</c>, so the slot <c>chapter/old</c>
	/// and the previous version of the slot <c>chapter</c> would be the same key. A slot name whose last
	/// segment (after a <c>'/'</c>) has either shape, or a metadata file's (<c>meta</c>,
	/// <c>meta_&lt;version&gt;</c>), is therefore refused, ignoring letter case (a
	/// case-insensitive file system would make <c>OLD</c> the same file), and always, whether or not the
	/// game keeps versions, so turning backups on later never strands an existing slot. A slot with no
	/// <c>'/'</c> may be called anything, <c>old</c> included.
	/// </para>
	/// </remarks>
	public static class SlotVersionNames
	{
		/// <summary>The save a slot held before its last save.</summary>
		public const string Previous = "old";

		/// <summary>The start of every backup name.</summary>
		public const string BackupPrefix = "backup_";

		/// <summary>Longest backup tag, in characters.</summary>
		public const int MaxTagLength = 32;

		/// <summary>The last segment of the live save's metadata file: <c>slot/meta</c>.</summary>
		public const string Metadata = "meta";

		/// <summary>Starts the last segment of a version's metadata file: <c>slot/meta_&lt;version&gt;</c>.</summary>
		public const string MetadataPrefix = "meta_";

		// "yyyyMMdd-HHmmss"
		private const int TimestampLength = 15;

		/// <summary>
		/// Builds <c>backup_&lt;tag&gt;-&lt;yyyyMMdd-HHmmss&gt;</c> from <paramref name="tag"/> and
		/// <paramref name="timestampUtc"/>, which is converted to UTC when it is local time. Seconds are
		/// the resolution: two backups with one tag in the same second share a name.
		/// </summary>
		/// <exception cref="ArgumentException">The tag is empty, too long, or not ASCII letters and digits.</exception>
		public static string Backup(string tag, DateTime timestampUtc)
		{
			if (IsValidTag(tag) == false)
				throw new ArgumentException(
					$"[SlotVersionNames] Backup tag '{tag}' must be 1 to {MaxTagLength} ASCII letters or digits.", nameof(tag));

			if (timestampUtc.Kind == DateTimeKind.Local)
				timestampUtc = timestampUtc.ToUniversalTime();

			var length = BackupPrefix.Length + tag.Length + 1 + TimestampLength;

			return string.Create(length, (tag, timestampUtc), static (span, state) =>
			{
				BackupPrefix.AsSpan().CopyTo(span);
				var offset = BackupPrefix.Length;
				state.tag.AsSpan().CopyTo(span[offset..]);
				offset += state.tag.Length;
				span[offset++] = '-';

				var time = state.timestampUtc;
				WriteDigits(span, ref offset, time.Year, 4);
				WriteDigits(span, ref offset, time.Month, 2);
				WriteDigits(span, ref offset, time.Day, 2);
				span[offset++] = '-';
				WriteDigits(span, ref offset, time.Hour, 2);
				WriteDigits(span, ref offset, time.Minute, 2);
				WriteDigits(span, ref offset, time.Second, 2);
			});
		}

		/// <summary>
		/// Splits a backup name into its tag and its UTC timestamp. False for <see cref="Previous"/> and
		/// anything that isn't a well-formed backup name (a date that doesn't exist included).
		/// </summary>
		public static bool TryParseBackup(ReadOnlySpan<char> version, out ReadOnlySpan<char> tag, out DateTime timestampUtc)
		{
			tag = default;
			timestampUtc = default;

			if (MatchesBackupShape(version, ignoreCase: false, out var tagLength) == false)
				return false;

			var digits = version[(version.Length - TimestampLength)..];
			var year = ReadDigits(digits, 0, 4);
			var month = ReadDigits(digits, 4, 2);
			var day = ReadDigits(digits, 6, 2);
			var hour = ReadDigits(digits, 9, 2);
			var minute = ReadDigits(digits, 11, 2);
			var second = ReadDigits(digits, 13, 2);

			if (year < 1 || month < 1 || month > 12 || day < 1 || day > DateTime.DaysInMonth(year, month)
				|| hour > 23 || minute > 59 || second > 59)
				return false;

			tag = version.Slice(BackupPrefix.Length, tagLength);
			timestampUtc = new DateTime(year, month, day, hour, minute, second, DateTimeKind.Utc);
			return true;
		}

		/// <summary>Whether <paramref name="version"/> is <see cref="Previous"/> or a well-formed backup name.</summary>
		public static bool IsValid(ReadOnlySpan<char> version)
			=> version.SequenceEqual(Previous.AsSpan()) || TryParseBackup(version, out _, out _);

		/// <summary>
		/// Whether a slot name is refused because its last segment (after a <c>'/'</c>) looks like a
		/// version name, in any letter case.
		/// </summary>
		public static bool IsReservedSlot(ReadOnlySpan<char> slot)
		{
			var separator = slot.LastIndexOf('/');
			return separator >= 0 && IsReservedSegment(slot[(separator + 1)..]);
		}

		/// <summary>Throws when <paramref name="version"/> isn't a valid version name.</summary>
		/// <exception cref="ArgumentNullException"><paramref name="version"/> is null.</exception>
		/// <exception cref="ArgumentException"><paramref name="version"/> is neither <c>old</c> nor a backup name.</exception>
		public static void ThrowIfInvalid(string version, string parameterName = "version")
		{
			// Never [Conditional]: caller input on public entry points.
			if (version == null)
				throw new ArgumentNullException(parameterName);

			if (IsValid(version.AsSpan()) == false)
				throw new ArgumentException(
					$"[SlotVersionNames] '{version}' is not a version name: use '{Previous}' or " +
					$"SlotVersionNames.Backup(tag, time) ('{BackupPrefix}<tag>-<yyyyMMdd-HHmmss>').", parameterName);
		}

		/// <summary>Throws when <paramref name="slot"/> is reserved (see <see cref="IsReservedSlot"/>).</summary>
		public static void ThrowIfReservedSlot(string slot)
		{
			// Never [Conditional]: caller input.
			if (slot != null && IsReservedSlot(slot.AsSpan()))
				throw new ArgumentException(
					$"[SlotVersionNames] Slot '{slot}' ends in a segment reserved for kept versions and metadata files ('{Previous}', " +
					$"'{BackupPrefix}<tag>-<yyyyMMdd-HHmmss>', '{Metadata}' or '{MetadataPrefix}<version>', in any letter case). " +
					"Rename the slot's last segment.", nameof(slot));
		}

		/// <summary>The storage key of <paramref name="version"/> of <paramref name="slot"/>: <c>slot/version</c>.</summary>
		public static string BuildKey(string slot, string version) => string.Concat(slot, "/", version);

		/// <summary>
		/// The storage key of the metadata file of <paramref name="slot"/>'s live save (<paramref name="version"/>
		/// null): <c>slot/meta</c>, or of one of its versions: <c>slot/meta_&lt;version&gt;</c>.
		/// </summary>
		public static string MetadataKey(string slot, string version = null)
			=> version == null ? string.Concat(slot, "/", Metadata) : string.Concat(slot, "/", MetadataPrefix, version);

		/// <summary>Whether <paramref name="key"/> is a metadata file of exactly <paramref name="slot"/> (live or a version's).</summary>
		internal static bool IsMetadataKeyOf(string key, string slot)
		{
			if (key == null || key.Length <= slot.Length + 1 || key[slot.Length] != '/'
				|| key.AsSpan(0, slot.Length).SequenceEqual(slot.AsSpan()) == false)
				return false;

			var segment = key.AsSpan(slot.Length + 1);

			return segment.SequenceEqual(Metadata.AsSpan())
				|| segment.Length > MetadataPrefix.Length && segment.StartsWith(MetadataPrefix.AsSpan()) && IsValid(segment[MetadataPrefix.Length..]);
		}

		/// <summary>
		/// Splits <paramref name="storageKey"/> when it is a version key: its last segment has a version
		/// shape (any letter case) and something precedes it. Both outputs are slices of the key.
		/// </summary>
		public static bool TryGetVersionKey(ReadOnlySpan<char> storageKey, out ReadOnlySpan<char> slot, out ReadOnlySpan<char> version)
		{
			var separator = storageKey.LastIndexOf('/');

			if (separator > 0 && IsReservedSegment(storageKey[(separator + 1)..]))
			{
				slot = storageKey[..separator];
				version = storageKey[(separator + 1)..];
				return true;
			}

			slot = default;
			version = default;
			return false;
		}

		/// <summary>
		/// The shape test behind reservation and key grouping: <c>old</c>, or
		/// <c>backup_&lt;tag&gt;-&lt;8 digits&gt;-&lt;6 digits&gt;</c>, or a metadata file's <c>meta</c> or
		/// <c>meta_</c> followed by either; letters in any case, digits not checked as a date.
		/// </summary>
		internal static bool IsReservedSegment(ReadOnlySpan<char> segment)
		{
			if (segment.Equals(Metadata.AsSpan(), StringComparison.OrdinalIgnoreCase))
				return true;

			// A version's metadata file: "meta_" followed by a version shape.
			if (segment.Length > MetadataPrefix.Length
				&& segment[..MetadataPrefix.Length].Equals(MetadataPrefix.AsSpan(), StringComparison.OrdinalIgnoreCase))
				segment = segment[MetadataPrefix.Length..];

			return segment.Equals(Previous.AsSpan(), StringComparison.OrdinalIgnoreCase)
				|| MatchesBackupShape(segment, ignoreCase: true, out _);
		}

		private static bool MatchesBackupShape(ReadOnlySpan<char> name, bool ignoreCase, out int tagLength)
		{
			tagLength = name.Length - BackupPrefix.Length - 1 - TimestampLength;

			if (tagLength < 1 || tagLength > MaxTagLength)
				return false;

			var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

			if (name[..BackupPrefix.Length].Equals(BackupPrefix.AsSpan(), comparison) == false)
				return false;

			if (IsValidTag(name.Slice(BackupPrefix.Length, tagLength)) == false)
				return false;

			var rest = name[(BackupPrefix.Length + tagLength)..];

			if (rest[0] != '-' || rest[9] != '-')
				return false;

			for (var i = 1; i < rest.Length; i++)
				if (i != 9 && (rest[i] < '0' || rest[i] > '9'))
					return false;

			return true;
		}

		private static bool IsValidTag(ReadOnlySpan<char> tag)
		{
			if (tag.IsEmpty || tag.Length > MaxTagLength)
				return false;

			foreach (var c in tag)
				if ((c >= '0' && c <= '9' || c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z') == false)
					return false;

			return true;
		}

		private static bool IsValidTag(string tag) => tag != null && IsValidTag(tag.AsSpan());

		private static void WriteDigits(Span<char> span, ref int offset, int value, int count)
		{
			for (var i = count - 1; i >= 0; i--)
			{
				span[offset + i] = (char)('0' + value % 10);
				value /= 10;
			}

			offset += count;
		}

		private static int ReadDigits(ReadOnlySpan<char> text, int start, int count)
		{
			var value = 0;

			for (var i = 0; i < count; i++)
				value = value * 10 + (text[start + i] - '0');

			return value;
		}
	}
}
