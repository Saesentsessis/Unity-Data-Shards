using System;
using NUnit.Framework;
using Unity.Collections.LowLevel.Unsafe;

namespace Saesentsessis.Persistence.Samples.Autosave.Tests
{
	/// <summary>The sizes the types document, and how settings store their time.</summary>
	public class DataLayoutTests
	{
		[Test]
		public void SizeOf_HandlesAndState_AreAsDocumented()
		{
			Assert.AreEqual(8, UnsafeUtility.SizeOf<AutoSaver>());
			Assert.AreEqual(16, UnsafeUtility.SizeOf<AutoSaveBlocker>());
			Assert.AreEqual(32, UnsafeUtility.SizeOf<AutoSaverState>());
			Assert.AreEqual(8, UnsafeUtility.SizeOf<TriggerBlockCounts>());
			Assert.AreEqual(3 * IntPtr.Size + 8, UnsafeUtility.SizeOf<AutoSaveBlockerSource>());
		}

		[TestCase(1000, 1)]
		[TestCase(1001, 2)]
		[TestCase(300000, 300)]
		public void Interval_Milliseconds_RoundUpToWholeSeconds(int milliseconds, int seconds)
		{
			var settings = new AutoSaveSettings("slot", TimeSpan.FromMilliseconds(milliseconds), 1, AutoSaveTriggers.Interval);

			Assert.AreEqual(TimeSpan.FromSeconds(seconds), settings.Interval);
		}

		[Test]
		public void Settings_OutOfRange_Throw()
		{
			Assert.Throws<ArgumentNullException>(() => _ = new AutoSaveSettings("", TimeSpan.FromSeconds(1), 1, AutoSaveTriggers.All));
			Assert.Throws<ArgumentOutOfRangeException>(() => _ = new AutoSaveSettings("slot", TimeSpan.FromMilliseconds(999), 1, AutoSaveTriggers.All));
			Assert.Throws<ArgumentOutOfRangeException>(() => _ = new AutoSaveSettings("slot", TimeSpan.MaxValue, 1, AutoSaveTriggers.All));
			Assert.Throws<ArgumentOutOfRangeException>(() => _ = new AutoSaveSettings("slot", TimeSpan.FromSeconds(1), 0, AutoSaveTriggers.All));
		}

		[Test]
		public void Settings_LeftEmpty_ReadAsTheDefaults()
		{
			var settings = default(AutoSaveSettings);

			Assert.AreEqual(AutoSaveSettings.Default.Slot, settings.Slot);
			Assert.AreEqual(AutoSaveSettings.Default.Interval, settings.Interval);
			Assert.AreEqual(AutoSaveSettings.Default.MaxAutosaves, settings.MaxAutosaves);
			Assert.AreEqual(AutoSaveSettings.Default.Tag, settings.Tag);
		}
	}
}
