using System;
using System.Collections.Generic;
using NUnit.Framework;
using Saesentsessis.Persistence.Configuration.Layout;
using Saesentsessis.Persistence.Configuration.Storage;
using Saesentsessis.Persistence.Configuration.Storage.Transforms;
using Saesentsessis.Persistence.Editor.Attributes;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Saesentsessis.Persistence.EditorTests
{
	/// <summary>
	/// That <c>[SubclassPicker]</c> offers every descriptor the package ships, in the right group. The picker itself is
	/// tested in <see cref="Attributes.SubclassPickerTests"/>.
	/// </summary>
	public class DescriptorPickerTests
	{
		private sealed class Holder : ScriptableObject
		{
			[SerializeReference] public IStorageDescriptor storage;
		}

		private static List<Type> CandidateTypes(Type baseType)
		{
			var types = new List<Type>();

			foreach (SubclassCandidate candidate in SubclassPickerDrawer.GetCandidates(baseType))
				types.Add(candidate.Type);

			return types;
		}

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

		[Test]
		public void DuplicatedTransform_KeepsItsSettingsAndGetsItsOwnCopy()
		{
			var holder = ScriptableObject.CreateInstance<Holder>();

			try
			{
				holder.storage = new TransformStorageDescriptor();
				using var serialized = new SerializedObject(holder);
				SerializedProperty transforms = serialized.FindProperty("storage.transforms");
				transforms.arraySize = 1;
				transforms.GetArrayElementAtIndex(0).managedReferenceValue = new XorTransformDescriptor();
				SerializedProperty pattern = transforms.GetArrayElementAtIndex(0).FindPropertyRelative("pattern");
				pattern.arraySize = 1;
				pattern.GetArrayElementAtIndex(0).intValue = 7;
				transforms.GetArrayElementAtIndex(0).DuplicateCommand();
				// As the Inspector does before it draws again: the copy is made from the object, not from pending edits.
				serialized.ApplyModifiedPropertiesWithoutUndo();
				serialized.Update();
				Assert.AreEqual(transforms.GetArrayElementAtIndex(0).managedReferenceId,
					transforms.GetArrayElementAtIndex(1).managedReferenceId, "Duplicating shares the object.");

				SubclassPickerDrawer.Unshare(transforms.GetArrayElementAtIndex(1));

				Assert.AreEqual(7, PatternByte(1).intValue, "The copy keeps the settings.");
				PatternByte(1).intValue = 9;
				serialized.ApplyModifiedPropertiesWithoutUndo();
				serialized.Update();
				Assert.AreEqual(7, PatternByte(0).intValue);
				Assert.AreEqual(9, PatternByte(1).intValue);

				SerializedProperty PatternByte(int index) => transforms.GetArrayElementAtIndex(index)
					.FindPropertyRelative("pattern").GetArrayElementAtIndex(0);
			}
			finally
			{
				Object.DestroyImmediate(holder);
			}
		}
	}
}
