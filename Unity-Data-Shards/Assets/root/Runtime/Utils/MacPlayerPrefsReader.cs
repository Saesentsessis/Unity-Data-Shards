#if UNITY_STANDALONE_OSX || UNITY_EDITOR_OSX
using System;
using System.Buffers;
using UnityEngine;

namespace Saesentsessis.Persistence.Utils
{
	/// <summary>Lists PlayerPrefs keys on macOS, which keeps them in the user's preferences.</summary>
	/// <remarks>
	/// <para>
	/// Asks macOS, not the property list under <c>~/Library/Preferences</c>: a background process writes that file, and
	/// a key was in it only 4 to 5 seconds after <c>PlayerPrefs.Save()</c> (measured on macOS 15).
	/// </para>
	/// <para>
	/// Unity's documentation and other sources disagree about the domain's name, and a wrong one looks like "no saves
	/// exist". So all known names are tried, and a domain counts only if PlayerPrefs has the key that was found in it.
	/// </para>
	/// </remarks>
	internal sealed class MacPlayerPrefsReader : IPlayerPrefsReader
	{
		private const int StackCharacters = 256;

		private readonly string[] _domains =
		{
			// The first one is what a 6000.3 player uses
			$"com.{Application.companyName}.{Application.productName}",
			Application.identifier,
			$"unity.{Application.companyName}.{Application.productName}"
		};

		private PrefsKeyBuffer _buffer;

		public ReadOnlySpan<string> EnumerateKeys(string postfix)
		{
			foreach (string domain in _domains)
			{
				_buffer.Reset(_buffer.Storage);

				if (string.IsNullOrEmpty(domain))
					continue;

				IntPtr keys = CorePreferences.CopyKeys(domain);

				if (keys == IntPtr.Zero)
					continue;

				try
				{
					AddMatches(keys, postfix);
				}
				finally
				{
					CorePreferences.Release(keys);
				}

				if (_buffer.Keys.Length > 0 && PlayerPrefs.HasKey(_buffer.Keys[0] + postfix))
					return _buffer.Keys;
			}

			_buffer.Reset(_buffer.Storage);

			return ReadOnlySpan<string>.Empty;
		}

		private void AddMatches(IntPtr keys, string postfix)
		{
			Span<char> stack = stackalloc char[StackCharacters];
			int count = CorePreferences.CountOf(keys);

			for (int i = 0; i < count; i++)
			{
				IntPtr key = CorePreferences.KeyAt(keys, i);
				int length = CorePreferences.LengthOf(key);
				char[] rented = length > StackCharacters ? ArrayPool<char>.Shared.Rent(length) : null;
				Span<char> characters = (rented ?? stack)[..length];
				CorePreferences.CopyCharacters(key, characters);

				if (length > postfix.Length && characters.EndsWith(postfix))
					_buffer.Add(characters[..^postfix.Length]);

				if (rented != null)
					ArrayPool<char>.Shared.Return(rented);
			}
		}

		public void Dispose()
		{
			_buffer.Reset(Array.Empty<string>());
		}
	}
}
#endif
