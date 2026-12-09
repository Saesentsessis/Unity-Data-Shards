using System.IO;
using NUnit.Framework;
using Saesentsessis.Persistence.Editor.SaveViewer;
using UnityEngine;

namespace Saesentsessis.Persistence.Editor.Tests
{
	/// <summary>
	/// What the Save Viewer and the descriptor docs tell a user, held to what the code does.
	/// </summary>
	public class SaveViewerTextTests
	{
		[Test]
		public void UnreadableSlot_IsNotDescribedAsAChecksumFailure()
		{
			// Unreadable means the bytes never arrived (I/O, permissions, a transform that rejected them);
			// a failed checksum is Corrupted. The viewer used to show the second message for both.
			var unreadable = SaveViewerWindow.DescribeStatus(SaveSlotStatus.Unreadable);
			var corrupted = SaveViewerWindow.DescribeStatus(SaveSlotStatus.Corrupted);

			Assert.AreNotEqual(corrupted, unreadable);
			StringAssert.DoesNotContain("checksum", unreadable);
			StringAssert.Contains("could not be read", unreadable);
			StringAssert.Contains("checksum", corrupted);
		}

		[Test]
		public void RelativeStorageRoot_InTheEditor_ResolvesAgainstTheProjectFolder()
		{
			// FileStorageDescriptor's remarks say so; they used to name the Unity installation instead.
			var projectFolder = Path.GetDirectoryName(Application.dataPath);

			Assert.AreEqual(Path.GetFullPath(projectFolder), Path.GetFullPath("."));
		}
	}
}
