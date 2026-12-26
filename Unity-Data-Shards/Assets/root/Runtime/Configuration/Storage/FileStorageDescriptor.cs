using System;
using Saesentsessis.Persistence.Attributes;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Storage;
using UnityEngine;

namespace Saesentsessis.Persistence.Configuration.Storage
{
	/// <summary>
	/// Builds a <see cref="FileStorage"/> — the default backend, with no practical size ceiling.
	/// </summary>
	/// <remarks>
	/// Both fields feed straight into the constructor, which normalizes the root and confines every
	/// key beneath it. A root left empty resolves to <c>Application.persistentDataPath</c>, which is
	/// what a shipped game almost always wants. A relative root resolves against the process working
	/// directory: the project folder in the editor, and something platform-dependent in a player, so
	/// use an absolute root (or none) for anything that ships.
	/// </remarks>
	[Serializable]
	public sealed class FileStorageDescriptor : IStorageDescriptor
	{
		[Tooltip("Empty - Application.persistentDataPath")]
		[SerializeField, SystemPath(isDirectory: true)] private string rootDirectory;

		[Tooltip("Appended to every key. Saves land at <root>/<key>.<extension>.")]
		[SerializeField] private string fileExtension = "save";

		[Tooltip("Every listing deletes the .tmp and stale .bak files crashed writes left behind. Needs Safe Concurrency.")]
		[SerializeField] private bool deleteLeftoversWhenListing;

		[Tooltip("Reads every written file back and compares it before it replaces the old save. One more read per file.")]
		[SerializeField] private bool verifyWrites;

		/// <inheritdoc />
		public IStorage Create()
			=> new FileStorage(rootDirectory, fileExtension, deleteLeftoversWhenListing, verifyWrites);
	}
}