using UnityEngine;

namespace Saesentsessis.Persistence.Attributes
{
	/// <summary>
	/// Lets you pick the class of a <c>[SerializeReference]</c> field in the Inspector. On an array or a list, of each element.
	/// </summary>
	/// <remarks>
	/// Offers the classes that fit the field and that Unity can store in it: not abstract, not generic, marked
	/// <c>[Serializable]</c>, with a constructor without parameters, which can be private.
	/// </remarks>
	internal sealed class SubclassPickerAttribute : PropertyAttribute
	{
	}
}
