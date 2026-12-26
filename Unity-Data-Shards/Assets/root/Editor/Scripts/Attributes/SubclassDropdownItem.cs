using UnityEditor.IMGUI.Controls;

namespace Saesentsessis.Persistence.Editor.Attributes
{
	/// <summary>A row that carries the class it picks.</summary>
	/// <remarks>Not through <see cref="AdvancedDropdownItem.id"/>: Unity overwrites it while it builds the menu.</remarks>
	internal sealed class SubclassDropdownItem : AdvancedDropdownItem
	{
		public readonly SubclassCandidate Candidate;

		public SubclassDropdownItem(string name, in SubclassCandidate candidate) : base(name) => Candidate = candidate;
	}
}
