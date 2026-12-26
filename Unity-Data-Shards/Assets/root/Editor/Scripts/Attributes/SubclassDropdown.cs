using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditor.IMGUI.Controls;
using UnityEngine;

namespace Saesentsessis.Persistence.Editor.Attributes
{
	/// <summary>The searchable menu of <see cref="SubclassPickerDrawer"/>, with submenus if the classes come from several namespaces.</summary>
	internal sealed class SubclassDropdown : AdvancedDropdown
	{
		/// <summary>The row that clears the field.</summary>
		internal const string NullDisplayName = "None";

		private const float MinimumHeight = 220f;

		private readonly Type _baseType;
		private readonly SubclassCandidate[] _candidates;
		private readonly Action<Type> _onSelected;

		/// <param name="candidates">Sorted by <see cref="SubclassCandidate.SortKey"/>.</param>
		/// <param name="onSelected">Gets null for "None".</param>
		public SubclassDropdown(AdvancedDropdownState state, Type baseType, SubclassCandidate[] candidates, Action<Type> onSelected) : base(state)
		{
			_baseType = baseType;
			_candidates = candidates;
			_onSelected = onSelected;

			minimumSize = new Vector2(minimumSize.x, MinimumHeight);
		}

		internal AdvancedDropdownItem CreateItems()
		{
			var root = new AdvancedDropdownItem(ObjectNames.NicifyVariableName(_baseType.Name));

			root.AddChild(new SubclassDropdownItem(NullDisplayName, default));
			root.AddSeparator();

			if (_candidates.Length == 0)
			{
				root.AddChild(new AdvancedDropdownItem($"No [Serializable] class for {_baseType.Name}") { enabled = false });
				return root;
			}

			// Sorted, so the first and the last one tell. A single submenu would only be one more click
			bool hasGroups = _candidates[0].Group != _candidates[_candidates.Length - 1].Group;
			var groups = new Dictionary<string, AdvancedDropdownItem>();

			foreach (SubclassCandidate candidate in _candidates)
			{
				AdvancedDropdownItem parent = root;

				if (hasGroups && candidate.Group.Length > 0 && groups.TryGetValue(candidate.Group, out parent) == false)
				{
					parent = new AdvancedDropdownItem(candidate.Group);
					groups.Add(candidate.Group, parent);
					root.AddChild(parent);
				}

				parent.AddChild(new SubclassDropdownItem(candidate.DisplayName, candidate));
			}

			return root;
		}

		protected override AdvancedDropdownItem BuildRoot() => CreateItems();

		protected override void ItemSelected(AdvancedDropdownItem item)
		{
			if (item is SubclassDropdownItem picked)
				_onSelected(picked.Candidate.Type);
		}
	}
}
