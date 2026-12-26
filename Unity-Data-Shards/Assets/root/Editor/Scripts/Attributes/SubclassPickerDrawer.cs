using System;
using System.Collections.Generic;
using System.Reflection;
using Saesentsessis.Persistence.Attributes;
using UnityEditor;
using UnityEditor.IMGUI.Controls;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Saesentsessis.Persistence.Editor.Attributes
{
	/// <summary>Draws a field with <see cref="SubclassPickerAttribute"/>: a menu of classes, and below it the fields of the picked one.</summary>
	/// <remarks>The texts are made once per class, so redrawing doesn't build them again.</remarks>
	[CustomPropertyDrawer(typeof(SubclassPickerAttribute))]
	internal sealed class SubclassPickerDrawer : PropertyDrawer
	{
		private const float LabelGap = 2f;
		private const string WrongField = "[SubclassPicker] needs [SerializeReference] on the same field.";

		// A domain reload clears them, and only a domain reload brings new classes
		private static readonly Dictionary<Type, SubclassCandidate[]> CandidatesByBaseType = new();
		private static readonly Dictionary<Type, GUIContent> ContentByType = new();
		// By property path: a menu that is opened again still has its search text
		private static readonly Dictionary<string, AdvancedDropdownState> DropdownStates = new();
		private static readonly GUIContent NullContent = new(SubclassDropdown.NullDisplayName, "Nothing is picked. Click to pick a class.");
		private static readonly GUIContent MixedContent = new("\u2014", "The selected objects have different values.");

		/// <summary>The classes for a field of this type, sorted. The array is cached: don't change it.</summary>
		internal static SubclassCandidate[] GetCandidates(Type baseType)
		{
			if (CandidatesByBaseType.TryGetValue(baseType, out SubclassCandidate[] cached))
				return cached;

			var candidates = new List<SubclassCandidate>();

			if (IsSelectable(baseType))
				candidates.Add(new SubclassCandidate(baseType));

			foreach (Type type in TypeCache.GetTypesDerivedFrom(baseType))
			{
				if (IsSelectable(type))
					candidates.Add(new SubclassCandidate(type));
			}

			candidates.Sort(static (left, right) => string.CompareOrdinal(left.SortKey, right.SortKey));

			cached = candidates.ToArray();
			CandidatesByBaseType.Add(baseType, cached);

			return cached;
		}

		/// <summary>Whether Unity can store an object of the class in a <c>[SerializeReference]</c> field, and the picker can create one.</summary>
		internal static bool IsSelectable(Type type) =>
			type.IsClass && type.IsAbstract == false && type.IsGenericType == false &&
			// Unity drops others without a word
			type.IsDefined(typeof(SerializableAttribute), false) &&
			// These belong in an ordinary object field
			typeof(Object).IsAssignableFrom(type) == false &&
			type.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null) != null;

		/// <summary>The declared type of the field, or of the elements of an array or list. Null if it can't be found.</summary>
		internal static Type FieldTypeOf(SerializedProperty property)
		{
			// "Assembly Namespace.Outer/Nested"
			string name = property.managedReferenceFieldTypename;
			int space = name.IndexOf(' ');

			return space < 0 ? null : Type.GetType($"{name.Substring(space + 1).Replace('/', '+')}, {name.Substring(0, space)}");
		}

		/// <summary>Gives each object a new instance of the class, or null. Can be undone.</summary>
		internal static void Pick(Object[] targets, string propertyPath, Type type)
		{
			foreach (Object target in targets)
			{
				// Deleted while the menu was open
				if (target == null)
					continue;

				using var serializedObject = new SerializedObject(target);
				SerializedProperty property = serializedObject.FindProperty(propertyPath);

				if (property == null)
					continue;

				property.managedReferenceValue = type == null ? null : Activator.CreateInstance(type, true);
				// Otherwise it looks as if nothing had happened
				property.isExpanded = type != null;
				serializedObject.ApplyModifiedProperties();
			}
		}

		/// <summary>
		/// Gives an element of an array or list a copy of its object if an element before it has the same one.
		/// </summary>
		/// <remarks>
		/// Unity's "Duplicate Array Element" copies the reference, so an edit of one element would change both.
		/// </remarks>
		internal static void Unshare(SerializedProperty property)
		{
			object value = property.managedReferenceValue;
			string path = property.propertyPath;

			if (value == null || path[path.Length - 1] != ']' || property.serializedObject.isEditingMultipleObjects)
				return;

			int bracket = path.LastIndexOf('[');
			int index = int.Parse(path.Substring(bracket + 1, path.Length - bracket - 2));
			string array = path.Substring(0, bracket + 1);

			for (int i = 0; i < index; i++)
			{
				using SerializedProperty other = property.serializedObject.FindProperty($"{array}{i}]");

				if (other.managedReferenceId != property.managedReferenceId)
					continue;

				// Copies what Unity serializes, with nested references. EditorJsonUtility would lose references to objects that aren't saved
				property.managedReferenceValue = JsonUtility.FromJson(JsonUtility.ToJson(value), value.GetType());
				return;
			}
		}

		private static GUIContent ContentOf(SerializedProperty property)
		{
			if (property.hasMultipleDifferentValues)
				return MixedContent;

			// The type name that Unity has for it is a new string every time
			object value = property.managedReferenceValue;

			if (value == null)
				return NullContent;

			Type type = value.GetType();

			if (ContentByType.TryGetValue(type, out GUIContent content) == false)
			{
				content = new GUIContent(ObjectNames.NicifyVariableName(type.Name), type.FullName);
				ContentByType.Add(type, content);
			}

			return content;
		}

		// Objects with different classes have no fields in common that could be drawn
		private static bool HasFields(SerializedProperty property) => property.hasVisibleChildren && property.hasMultipleDifferentValues == false;

		private static void ShowDropdown(Rect button, SerializedProperty property)
		{
			Type baseType = FieldTypeOf(property);
			string path = property.propertyPath;

			if (baseType == null)
			{
				Debug.LogError($"[SubclassPicker] can't find the type '{property.managedReferenceFieldTypename}' of '{path}'.");
				return;
			}

			if (DropdownStates.TryGetValue(path, out AdvancedDropdownState state) == false)
			{
				state = new AdvancedDropdownState();
				DropdownStates.Add(path, state);
			}

			// By the time something is picked, the Inspector can have disposed the property and its SerializedObject
			Object[] targets = property.serializedObject.targetObjects;
			var dropdown = new SubclassDropdown(state, baseType, GetCandidates(baseType), type => Pick(targets, path, type));
			dropdown.Show(button);
		}

		// One by one: drawing the property itself could lead back to this drawer, without end
		private static void DrawFields(Rect position, float y, SerializedProperty property)
		{
			SerializedProperty field = property.Copy();
			SerializedProperty end = property.GetEndProperty();
			EditorGUI.indentLevel++;

			for (bool enter = true; field.NextVisible(enter) && SerializedProperty.EqualContents(field, end) == false; enter = false)
			{
				y += EditorGUIUtility.standardVerticalSpacing;

				float height = EditorGUI.GetPropertyHeight(field, true);
				EditorGUI.PropertyField(new Rect(position.x, y, position.width, height), field, true);
				y += height;
			}

			EditorGUI.indentLevel--;
		}

		private static void DrawPicker(Rect button, SerializedProperty property)
		{
			// The rect is final: the indentation of nested fields must not move it again
			int indent = EditorGUI.indentLevel;
			EditorGUI.indentLevel = 0;
			bool isClicked = EditorGUI.DropdownButton(button, ContentOf(property), FocusType.Keyboard);
			EditorGUI.indentLevel = indent;

			if (isClicked)
				ShowDropdown(button, property);
		}

		public override float GetPropertyHeight(SerializedProperty property, GUIContent label)
		{
			if (property.propertyType != SerializedPropertyType.ManagedReference)
				return EditorGUIUtility.singleLineHeight * 2f;

			float height = EditorGUIUtility.singleLineHeight;

			if (property.isExpanded == false || HasFields(property) == false)
				return height;

			SerializedProperty field = property.Copy();
			SerializedProperty end = property.GetEndProperty();

			for (bool enter = true; field.NextVisible(enter) && SerializedProperty.EqualContents(field, end) == false; enter = false)
				height += EditorGUIUtility.standardVerticalSpacing + EditorGUI.GetPropertyHeight(field, true);

			return height;
		}

		public override void OnGUI(Rect position, SerializedProperty property, GUIContent label)
		{
			if (property.propertyType != SerializedPropertyType.ManagedReference)
			{
				EditorGUI.HelpBox(position, WrongField, MessageType.Error);
				return;
			}

			// Before the event can edit anything, and not while drawing, because it allocates
			if (GUI.enabled && Event.current.type is not (EventType.Layout or EventType.Repaint))
				Unshare(property);

			var row = new Rect(position.x, position.y, position.width, EditorGUIUtility.singleLineHeight);
			var button = row;
			button.xMin = Math.Min(row.x + EditorGUIUtility.labelWidth + LabelGap, row.xMax);

			var name = row;
			name.xMax = button.xMin;

			label = EditorGUI.BeginProperty(position, label, property);
			bool hasFields = HasFields(property);

			if (hasFields)
				property.isExpanded = EditorGUI.Foldout(name, property.isExpanded, label, true);
			else
				EditorGUI.LabelField(name, label);

			DrawPicker(button, property);

			if (hasFields && property.isExpanded)
				DrawFields(position, row.yMax, property);

			EditorGUI.EndProperty();
		}
	}
}
