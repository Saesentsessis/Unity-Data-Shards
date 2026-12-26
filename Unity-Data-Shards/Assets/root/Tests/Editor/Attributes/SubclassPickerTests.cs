using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using Saesentsessis.Persistence.Attributes;
using Saesentsessis.Persistence.Editor.Attributes;
using UnityEditor;
using UnityEditor.IMGUI.Controls;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace Saesentsessis.Persistence.EditorTests.Attributes
{
	public interface IPickable
	{
	}

	[Serializable]
	public sealed class PickableZulu : IPickable
	{
		public int number;
		public List<int> numbers = new();
		public Object reference;
		[SerializeReference, SubclassPicker] public IPickable inner;
	}

	[Serializable]
	public sealed class PickableAlpha : IPickable
	{
		private PickableAlpha()
		{
		}
	}

	[Serializable]
	public abstract class AbstractPickable : IPickable
	{
	}

	[Serializable]
	public class GenericPickable<T> : IPickable
	{
	}

	[Serializable]
	public struct StructPickable : IPickable
	{
	}

	[Serializable]
	public sealed class PickableWithParameter : IPickable
	{
		public PickableWithParameter(int number) => _ = number;
	}

	public sealed class NotSerializablePickable : IPickable
	{
	}

	/// <summary>The menu of [SubclassPicker], picking from it, duplicated elements, and drawing.</summary>
	public class SubclassPickerTests
	{
		public interface INestedPickable
		{
		}

		[Serializable]
		public class NestedPickable : INestedPickable
		{
		}

		private sealed class Holder : ScriptableObject, IPickable
		{
			[SerializeReference, SubclassPicker] public IPickable[] items = Array.Empty<IPickable>();
			[SerializeReference, SubclassPicker] public INestedPickable nested;
			[SubclassPicker] public int wrongField;
		}

		private sealed class Window : EditorWindow
		{
			private UnityEditor.Editor _editor;
			private Exception _exception;

			public static Window Open(Object target)
			{
				var window = CreateInstance<Window>();
				window._editor = UnityEditor.Editor.CreateEditor(target);
				window.position = new Rect(50f, 50f, 400f, 600f);
				window.ShowPopup();

				return window;
			}

			public void Send(EventType type)
			{
				SendEvent(new Event { type = type, mousePosition = new Vector2(200f, 590f) });

				if (_exception != null)
					throw new AssertionException("Drawing failed", _exception);
			}

			private void OnGUI()
			{
				try
				{
					_editor.OnInspectorGUI();
				}
				catch (Exception exception) when (exception is not ExitGUIException)
				{
					_exception ??= exception;
				}
			}

			private void OnDestroy()
			{
				DestroyImmediate(_editor);
			}
		}

		private Holder _holder;

		[SetUp]
		public void CreateHolder() => _holder = ScriptableObject.CreateInstance<Holder>();

		[TearDown]
		public void DestroyHolder() => Object.DestroyImmediate(_holder);

		private static Type[] CandidateTypes(Type baseType) => SubclassPickerDrawer.GetCandidates(baseType).Select(candidate => candidate.Type).ToArray();

		// Sets the second element to the object of the first, as "Duplicate Array Element" does
		private SerializedObject DuplicateFirstItem(PickableZulu item)
		{
			_holder.items = new IPickable[] { item };
			var serializedObject = new SerializedObject(_holder);
			serializedObject.FindProperty("items").GetArrayElementAtIndex(0).DuplicateCommand();
			serializedObject.ApplyModifiedPropertiesWithoutUndo();
			Assert.AreSame(_holder.items[0], _holder.items[1], "Unity doesn't share them any more: Unshare can go.");

			return serializedObject;
		}

		[TestCase(typeof(PickableZulu), true)]
		[TestCase(typeof(PickableAlpha), true, TestName = "IsSelectable_PrivateConstructor")]
		[TestCase(typeof(NotSerializablePickable), false)]
		[TestCase(typeof(AbstractPickable), false)]
		[TestCase(typeof(GenericPickable<>), false)]
		[TestCase(typeof(GenericPickable<int>), false)]
		[TestCase(typeof(StructPickable), false)]
		[TestCase(typeof(PickableWithParameter), false)]
		[TestCase(typeof(Holder), false, TestName = "IsSelectable_UnityObject")]
		[TestCase(typeof(IPickable), false)]
		public void IsSelectable_OnlyWhatUnityCanStore(Type type, bool expected) => Assert.AreEqual(expected, SubclassPickerDrawer.IsSelectable(type));

		[Test]
		public void GetCandidates_AreSortedAndCached()
		{
			CollectionAssert.AreEqual(new[] { typeof(PickableAlpha), typeof(PickableZulu) }, CandidateTypes(typeof(IPickable)));
			Assert.AreSame(SubclassPickerDrawer.GetCandidates(typeof(IPickable)), SubclassPickerDrawer.GetCandidates(typeof(IPickable)));
		}

		[Test]
		public void GetCandidates_IncludeTheFieldsOwnClass() => CollectionAssert.AreEqual(new[] { typeof(NestedPickable) }, CandidateTypes(typeof(NestedPickable)));

		[Test]
		public void GetCandidates_WithoutClasses_IsEmpty() => Assert.IsEmpty(CandidateTypes(typeof(SubclassPickerTests)));

		[Test]
		public void Candidate_TakesItsTextsFromTheType()
		{
			var candidate = new SubclassCandidate(typeof(PickableAlpha));

			Assert.AreEqual("Pickable Alpha", candidate.DisplayName);
			Assert.AreEqual("Attributes", candidate.Group);
			Assert.AreEqual("Attributes/Pickable Alpha", candidate.SortKey);
		}

		[Test]
		public void Menu_HasSubmenusOnlyForSeveralGroups()
		{
			SubclassCandidate[] one = SubclassPickerDrawer.GetCandidates(typeof(IPickable));
			var two = new[] { one[0], one[1], new SubclassCandidate(typeof(Version)) };

			CollectionAssert.AreEqual(new[] { "None", "Pickable Alpha", "Pickable Zulu" }, Rows(one));
			CollectionAssert.AreEqual(new[] { "None", "Attributes", "System" }, Rows(two));
			Assert.AreEqual(2, Rows(Array.Empty<SubclassCandidate>()).Length, "None, and a note");

			static string[] Rows(SubclassCandidate[] candidates) =>
				new SubclassDropdown(new AdvancedDropdownState(), typeof(IPickable), candidates, _ => { }).CreateItems()
					.children.Select(item => item.name).Where(name => name != "SEPARATOR").ToArray();
		}

		[Test]
		public void FieldTypeOf_FindsElementAndNestedTypes()
		{
			_holder.items = new IPickable[1];
			using var serializedObject = new SerializedObject(_holder);

			Assert.AreEqual(typeof(IPickable), SubclassPickerDrawer.FieldTypeOf(serializedObject.FindProperty("items").GetArrayElementAtIndex(0)));
			Assert.AreEqual(typeof(INestedPickable), SubclassPickerDrawer.FieldTypeOf(serializedObject.FindProperty("nested")));
		}

		[Test]
		public void Pick_GivesEachObjectItsOwn()
		{
			var other = ScriptableObject.CreateInstance<Holder>();
			var deleted = ScriptableObject.CreateInstance<Holder>();
			Object.DestroyImmediate(deleted);

			try
			{
				_holder.items = new IPickable[1];
				other.items = new IPickable[1];
				var targets = new Object[] { _holder, deleted, other };
				SubclassPickerDrawer.Pick(targets, "items.Array.data[0]", typeof(PickableAlpha));

				Assert.IsInstanceOf<PickableAlpha>(_holder.items[0]);
				Assert.IsInstanceOf<PickableAlpha>(other.items[0]);
				Assert.AreNotSame(_holder.items[0], other.items[0]);

				SubclassPickerDrawer.Pick(targets, "items.Array.data[0]", null);
				Assert.IsNull(_holder.items[0]);
				Assert.DoesNotThrow(() => SubclassPickerDrawer.Pick(targets, "items.Array.data[5]", typeof(PickableAlpha)));
			}
			finally
			{
				Object.DestroyImmediate(other);
			}
		}

		[Test]
		public void Unshare_CopiesEverythingInADuplicatedElement()
		{
			var inner = new PickableZulu { number = 2 };
			var item = new PickableZulu { number = 1, numbers = { 1, 2 }, reference = _holder, inner = inner };
			using SerializedObject serializedObject = DuplicateFirstItem(item);
			SerializedProperty items = serializedObject.FindProperty("items");

			SubclassPickerDrawer.Unshare(items.GetArrayElementAtIndex(0));
			SubclassPickerDrawer.Unshare(items.GetArrayElementAtIndex(1));
			SerializedProperty copy = items.GetArrayElementAtIndex(1);
			copy.FindPropertyRelative("number").intValue = 10;
			copy.FindPropertyRelative("numbers").GetArrayElementAtIndex(0).intValue = 10;
			copy.FindPropertyRelative("inner.number").intValue = 20;
			serializedObject.ApplyModifiedPropertiesWithoutUndo();

			AssertItem((PickableZulu)_holder.items[0], 1, 1, 2);
			AssertItem((PickableZulu)_holder.items[1], 10, 10, 20);

			void AssertItem(PickableZulu actual, int number, int first, int innerNumber)
			{
				Assert.AreEqual(number, actual.number);
				CollectionAssert.AreEqual(new[] { first, 2 }, actual.numbers);
				Assert.AreSame(_holder, actual.reference);
				Assert.AreEqual(innerNumber, ((PickableZulu)actual.inner).number);
			}
		}

		[Test]
		public void Inspector_DrawsAndSeparatesDuplicates()
		{
			if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null)
				Assert.Ignore("Windows need a graphics device.");

			using (SerializedObject serializedObject = DuplicateFirstItem(new PickableZulu()))
			{
				SerializedProperty items = serializedObject.FindProperty("items");
				items.isExpanded = true;
				items.GetArrayElementAtIndex(0).isExpanded = true;
			}

			Window window = Window.Open(_holder);

			try
			{
				window.Send(EventType.Repaint);
				Assert.AreSame(_holder.items[0], _holder.items[1], "Drawing changes nothing.");

				window.Send(EventType.MouseDown);
				Assert.AreNotSame(_holder.items[0], _holder.items[1]);
				window.Send(EventType.Repaint);
			}
			finally
			{
				window.Close();
			}
		}
	}
}
