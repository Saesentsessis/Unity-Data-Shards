using System;
using System.Collections.Generic;
using NUnit.Framework;
using Saesentsessis.Persistence.Configuration.Layout;
using Saesentsessis.Persistence.Configuration.Storage;
using Saesentsessis.Persistence.Configuration.Storage.Transforms;
using Saesentsessis.Persistence.Editor.Attributes;
using UnityEngine;

namespace Saesentsessis.Persistence.EditorTests
{
	public interface ITestPickable { }

	[Serializable]
	public sealed class PickableZulu : ITestPickable { }

	[Serializable]
	public sealed class PickableAlpha : ITestPickable { }

	[Serializable]
	public sealed class PickableWithPrivateConstructor : ITestPickable
	{
		private PickableWithPrivateConstructor() { }
	}

	public sealed class NotSerializablePickable : ITestPickable { }

	[Serializable]
	public abstract class AbstractPickable : ITestPickable { }

	[Serializable]
	public class GenericPickable<T> : ITestPickable { }

	[Serializable]
	public struct StructPickable : ITestPickable { }

	[Serializable]
	public sealed class PickableWithoutDefaultConstructor : ITestPickable
	{
		public PickableWithoutDefaultConstructor(int value) { }
	}

	public sealed class ScriptableObjectPickable : ScriptableObject, ITestPickable { }

	/// <summary>
	/// The type list behind <c>[SubclassPicker]</c>: which types the dropdown may offer, and in what
	/// order.
	/// </summary>
	public class SubclassPickerTests
	{
		private static List<Type> CandidateTypes(Type baseType)
		{
			var types = new List<Type>();

			foreach (var candidate in SubclassPickerDrawer.GetCandidates(baseType))
				types.Add(candidate.Type);

			return types;
		}

		#region What may be offered

		[Test]
		public void IsSelectable_SerializableConcreteClass_IsOffered()
		{
			Assert.IsTrue(SubclassPickerDrawer.IsSelectable(typeof(PickableAlpha)));
		}

		[Test]
		public void IsSelectable_PrivateParameterlessConstructor_IsOffered()
		{
			// Activator can still build it, and Unity's serializer does not need a public one.
			Assert.IsTrue(SubclassPickerDrawer.IsSelectable(typeof(PickableWithPrivateConstructor)));
		}

		[TestCase(typeof(NotSerializablePickable), TestName = "IsSelectable_WithoutSerializableAttribute_IsNotOffered")]
		[TestCase(typeof(AbstractPickable), TestName = "IsSelectable_AbstractClass_IsNotOffered")]
		[TestCase(typeof(GenericPickable<>), TestName = "IsSelectable_OpenGenericClass_IsNotOffered")]
		[TestCase(typeof(StructPickable), TestName = "IsSelectable_Struct_IsNotOffered")]
		[TestCase(typeof(PickableWithoutDefaultConstructor), TestName = "IsSelectable_NoParameterlessConstructor_IsNotOffered")]
		[TestCase(typeof(ScriptableObjectPickable), TestName = "IsSelectable_UnityObject_IsNotOffered")]
		[TestCase(typeof(ITestPickable), TestName = "IsSelectable_Interface_IsNotOffered")]
		public void IsSelectable_TypeSerializeReferenceCannotHold_IsNotOffered(Type type)
		{
			// Each of these would be assigned and then silently fail to persist, or fail to construct.
			Assert.IsFalse(SubclassPickerDrawer.IsSelectable(type));
		}

		#endregion

		#region Candidate lists

		[Test]
		public void GetCandidates_ListsOnlySelectableImplementations()
		{
			var types = CandidateTypes(typeof(ITestPickable));

			CollectionAssert.AreEquivalent(
				new[] { typeof(PickableAlpha), typeof(PickableZulu), typeof(PickableWithPrivateConstructor) }, types);
		}

		[Test]
		public void GetCandidates_AreSortedByGroupThenDisplayName()
		{
			var keys = new List<string>();

			foreach (var candidate in SubclassPickerDrawer.GetCandidates(typeof(ITestPickable)))
				keys.Add(candidate.SortKey);

			var sorted = new List<string>(keys);
			sorted.Sort(string.CompareOrdinal);

			CollectionAssert.AreEqual(sorted, keys, "The dropdown shows candidates in the order they are returned.");
		}

		[Test]
		public void GetCandidates_SecondCall_ReturnsTheCachedArray()
		{
			// OnGUI asks every frame; the list must not be rebuilt each time.
			Assert.AreSame(SubclassPickerDrawer.GetCandidates(typeof(ITestPickable)),
				SubclassPickerDrawer.GetCandidates(typeof(ITestPickable)));
		}

		[Test]
		public void GetCandidates_TypeWithNoImplementations_IsEmpty()
		{
			Assert.AreEqual(0, SubclassPickerDrawer.GetCandidates(typeof(SubclassPickerTests)).Length);
		}

		[Test]
		public void Candidate_NamesAndGroupsComeFromTheTypeAndItsNamespace()
		{
			var alpha = new SubclassCandidate(typeof(PickableAlpha));

			Assert.AreEqual(typeof(PickableAlpha), alpha.Type);
			Assert.AreEqual("Pickable Alpha", alpha.DisplayName);
			Assert.AreEqual("EditorTests", alpha.Group, "The group is the last namespace segment.");
			Assert.AreEqual("EditorTests/Pickable Alpha", alpha.SortKey);
		}

		#endregion

		#region The package's own descriptors

		[Test]
		public void StorageDescriptors_AreAllOffered()
		{
			var types = CandidateTypes(typeof(IStorageDescriptor));

			CollectionAssert.Contains(types, typeof(FileStorageDescriptor));
			CollectionAssert.Contains(types, typeof(PlayerPrefsStorageDescriptor));
			CollectionAssert.Contains(types, typeof(TransformStorageDescriptor));
		}

		[Test]
		public void TransformDescriptors_AreAllOffered()
		{
			var types = CandidateTypes(typeof(ITransformDescriptor));

			CollectionAssert.Contains(types, typeof(XorTransformDescriptor));
			CollectionAssert.Contains(types, typeof(DeflateTransformDescriptor));
			CollectionAssert.Contains(types, typeof(AesCbcHmacTransformDescriptor));
		}

		[Test]
		public void LayoutDescriptors_AreAllOffered()
		{
			var types = CandidateTypes(typeof(ISaveLayoutDescriptor));

			CollectionAssert.Contains(types, typeof(SingleFileSaveLayoutDescriptor));
			CollectionAssert.Contains(types, typeof(MultiFileSaveLayoutDescriptor));
		}

		[Test]
		public void PackageDescriptors_AreGroupedByWhatTheyBuild()
		{
			foreach (var candidate in SubclassPickerDrawer.GetCandidates(typeof(ITransformDescriptor)))
				if (candidate.Type.Assembly == typeof(XorTransformDescriptor).Assembly)
					Assert.AreEqual("Transforms", candidate.Group, candidate.Type.Name);

			foreach (var candidate in SubclassPickerDrawer.GetCandidates(typeof(IStorageDescriptor)))
				if (candidate.Type.Assembly == typeof(FileStorageDescriptor).Assembly)
					Assert.AreEqual("Storage", candidate.Group, candidate.Type.Name);
		}

		#endregion
	}
}
