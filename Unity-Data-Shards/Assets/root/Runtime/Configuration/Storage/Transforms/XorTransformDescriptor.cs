using System;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Storage.Transforms;
using UnityEngine;

namespace Saesentsessis.Persistence.Configuration.Storage.Transforms
{
	/// <summary>
	/// Builds an <see cref="XorTransform"/> — byte masking with a repeating pattern.
	/// </summary>
	/// <remarks>
	/// <b>Obfuscation, not encryption.</b> An XOR mask is recovered instantly from known plaintext,
	/// and a save file is full of it — the <c>SHRD</c> magic sits at a fixed offset in every
	/// envelope. It stops a player editing a save in a text editor and nothing more; reach for
	/// <see cref="AesCbcHmacTransformDescriptor"/> when tamper <i>detection</i> matters.
	/// The pattern must not be empty or all zero: that would store the data unmasked, so
	/// <see cref="Create"/> throws instead.
	/// </remarks>
	[Serializable]
	public sealed class XorTransformDescriptor : ITransformDescriptor
	{
		[Tooltip("Repeated across the payload. Must not be empty or all zero.")]
		[SerializeField] private byte[] pattern;

		/// <inheritdoc />
		public IStorageTransform Create()
		{
			// Checked here so the message names the field to fill in, not the constructor's parameter.
			if (pattern == null || pattern.Length == 0 || Array.TrueForAll(pattern, static b => b == 0))
				throw new InvalidOperationException(
					$"[{nameof(XorTransformDescriptor)}] Pattern is empty or all zero, which would store the data " +
					"unmasked. Enter at least one non-zero byte.");

			return new XorTransform(pattern);
		}
	}
}