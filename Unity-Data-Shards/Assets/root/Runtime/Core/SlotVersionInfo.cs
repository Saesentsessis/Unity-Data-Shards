using System;

namespace Saesentsessis.Persistence.Core
{
	/// <summary>One kept version of a slot, as <see cref="IVersionedSaveLayout.ListVersionsAsync"/> reports it.</summary>
	public readonly struct SlotVersionInfo
	{
		/// <summary>The version name: <see cref="SlotVersionNames.Previous"/> or a backup name.</summary>
		public readonly string Name;

		/// <summary>
		/// When the kept save was made, in UTC ticks, or 0 when unknown. A backup's comes from its name;
		/// <c>old</c>'s from the storage's modification time, or from the save's own header when the
		/// storage reports none.
		/// </summary>
		public readonly long TimestampUtcTicks;

		/// <summary>
		/// Bytes of the version's own key. For <c>MultiFileSaveLayout</c> that is the envelope only: the
		/// shard files are shared with the live save and the other versions.
		/// </summary>
		public readonly long Size;

		public SlotVersionInfo(string name, long timestampUtcTicks, long size)
		{
			Name = name;
			TimestampUtcTicks = timestampUtcTicks;
			Size = size;
		}

		/// <summary>Whether this is the previous save (<see cref="SlotVersionNames.Previous"/>).</summary>
		public bool IsPrevious => Name == SlotVersionNames.Previous;

		public bool HasTimestamp => UtcTicks.IsValid(TimestampUtcTicks);

		public DateTime TimestampUtc => UtcTicks.ToDateTime(TimestampUtcTicks);

		/// <summary>The backup's tag (<c>auto</c>, <c>manual</c>...); false for <c>old</c>.</summary>
		public bool TryGetTag(out ReadOnlySpan<char> tag)
			=> SlotVersionNames.TryParseBackup(Name.AsSpan(), out tag, out _);

		public override string ToString() => Name;
	}
}
