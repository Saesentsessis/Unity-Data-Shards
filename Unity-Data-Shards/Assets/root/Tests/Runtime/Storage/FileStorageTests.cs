using System;
using System.Collections;
using System.IO;
using NUnit.Framework;
using Saesentsessis.Persistence.Core;
using Saesentsessis.Persistence.Layout;
using Saesentsessis.Persistence.Serialization;
using Saesentsessis.Persistence.Storage;
using Unity.Collections;
using UnityEngine.TestTools;

namespace Saesentsessis.Persistence.Tests
{
	public class FileStorageTests
	{
		private string _directory;
		private Storage.FileStorage _storage;

		[SetUp]
		public void SetUp()
		{
			_directory = Path.Combine(Path.GetTempPath(), "uds-tests-" + Guid.NewGuid().ToString("N"));
			_storage = new Storage.FileStorage(_directory);
		}

		[TearDown]
		public void TearDown()
		{
			if (Directory.Exists(_directory))
				Directory.Delete(_directory, recursive: true);
		}

		[UnityTest]
		public IEnumerator Delete_OfAKeyWhoseFolderDoesNotExist_IsANoOp([Values("missing", "missing/nested/key")] string key)
			=> AsyncTest.Run(async () =>
		{
			// IStorage promises that deleting an absent key does nothing. A multi-file delete reaches this
			// for shard files whose folder is already gone, and a fresh install has no root folder at all.
			Assert.IsFalse(Directory.Exists(_directory));

			await _storage.DeleteAsync(key);

			Assert.IsFalse(await _storage.ExistsAsync(key));
		});

		private static NativeArray<byte> Bytes(params byte[] values)
			=> new NativeArray<byte>(values, Allocator.Persistent);

		#region Path confinement

		// Every case below goes through ExistsAsync, which resolves the key synchronously before it
		// hands anything to the thread pool — so a rejected key throws on this thread rather than
		// landing in a task nobody inspects.

		[Test]
		public void AbsoluteRootDirectory_IsAccepted()
		{
			// The default root is Application.persistentDataPath, which is absolute, so an absolute
			// root is the *normal* case. Rejecting one would make the constructor parameter useless
			// and silently drop saves into the process working directory instead.
			Assert.DoesNotThrow(() => new Storage.FileStorage(_directory).Dispose());
			Assert.DoesNotThrow(() => _storage.ExistsAsync("slot"));
		}

		[Test]
		public void NestedKey_IsAccepted()
		{
			// MultiFileSaveLayout addresses shard files as "slot/<guid-hex>", so a separator inside
			// a key has to keep working — confinement must reject escapes, not subdirectories.
			Assert.DoesNotThrow(() => _storage.ExistsAsync("slot/0123456789abcdef0123456789abcdef"));
		}

		[Test]
		public void RootedKey_IsRejected()
		{
			// Path.Combine returns its second argument verbatim when that argument is rooted, so
			// without a confinement check this key simply *becomes* the path being written.
			var rooted = Path.Combine(Path.GetTempPath(), "uds-escape");

			Assert.Throws<InvalidPathException>(() => _storage.ExistsAsync(rooted));
		}

		[Test]
		public void TraversalKey_IsRejected()
		{
			// Path.Combine performs no normalisation, so "../../x" survives it intact and would pass
			// a prefix test on the combined string while resolving somewhere else entirely.
			Assert.Throws<InvalidPathException>(() => _storage.ExistsAsync("../escaped"));
			Assert.Throws<InvalidPathException>(() => _storage.ExistsAsync("a/../../escaped"));
			Assert.Throws<InvalidPathException>(() => _storage.ExistsAsync("a/b/../../../escaped"));
			Assert.Throws<InvalidPathException>(() => _storage.ExistsAsync("/absolute/unix/style"));
		}

		[TestCase("..\\escaped", TestName = "BackslashKey_Traversal_IsRejectedOnEveryPlatform")]
		[TestCase("slot\\shard", TestName = "BackslashKey_Nested_IsRejectedOnEveryPlatform")]
		[TestCase("\\leading", TestName = "BackslashKey_Leading_IsRejectedOnEveryPlatform")]
		[TestCase("trailing\\", TestName = "BackslashKey_Trailing_IsRejectedOnEveryPlatform")]
		[TestCase("a/b\\c", TestName = "BackslashKey_MixedWithForwardSlash_IsRejectedOnEveryPlatform")]
		public void BackslashKey_IsRejected(string key)
		{
			// Unconditional on purpose: no platform check. A backslash is a separator on Windows and
			// a file name character elsewhere, and on Android a file named with one could be written
			// but not read back (the read failed with "Could not open file"), so the key is refused
			// by name everywhere rather than left to what each platform makes of it.
			var exception = Assert.Throws<InvalidPathException>(() => _storage.ExistsAsync(key));

			StringAssert.Contains("backslash", exception.Message);
		}

		[Test]
		public void ForwardSlashKey_NestsOnEveryPlatform()
		{
			// The portable way to nest, and what MultiFileSaveLayout's shard keys use.
			Assert.DoesNotThrow(() => _storage.ExistsAsync("slot/shard"));
			Assert.DoesNotThrow(() => _storage.ExistsAsync("a/b/c"));
		}

		[Test]
		public void ExtensionWithABackslash_IsRejectedOnEveryPlatform()
		{
			Assert.Throws<InvalidPathException>(() => new Storage.FileStorage(_directory, "sa\\ve"));
		}

		[UnityTest]
		public IEnumerator BackslashKey_WritesNothingAnywhere() => AsyncTest.Run(async () =>
		{
			// Where the key would land if the backslash were honored as a separator and nothing
			// confined it: beside the save root, under the name the key ends with.
			var escaped = Path.Combine(Directory.GetParent(_directory).FullName, "escaped.save");
			Assert.IsFalse(File.Exists(escaped), "Left over from an earlier run; the test cannot tell anything.");

			var data = Bytes(1, 2, 3);
			var rejected = false;

			try
			{
				await _storage.WriteAsync("..\\escaped", data);
			}
			catch (InvalidPathException)
			{
				rejected = true;
			}
			finally
			{
				data.Dispose();
			}

			var created = Directory.Exists(_directory)
				? Directory.GetFiles(_directory, "*", SearchOption.AllDirectories).Length
				: 0;

			Assert.IsTrue(rejected, "A write must refuse the key as every other operation does.");
			Assert.IsFalse(File.Exists(escaped), "Nothing may appear next to the save root.");
			Assert.AreEqual(0, created, "A refused key must not create a file, the root included.");
		});

		[UnityTest]
		public IEnumerator BackslashKey_IsRefusedByEveryOperation() => AsyncTest.Run(async () =>
		{
			// One rule for the whole storage: a key that cannot be written must not be half-usable.
			const string key = "legacy\\save";
			var refused = 0;

			try { await _storage.ExistsAsync(key); }
			catch (InvalidPathException) { refused++; }

			try { (await _storage.TryReadAsync(key, Allocator.Persistent)).Dispose(); }
			catch (InvalidPathException) { refused++; }

			try { await _storage.DeleteAsync(key); }
			catch (InvalidPathException) { refused++; }

			var data = Bytes(1);

			try { await _storage.WriteAsync(key, data); }
			catch (InvalidPathException) { refused++; }
			finally { data.Dispose(); }

			Assert.AreEqual(4, refused);
		});

		[Test]
		public void BareDotDotKey_StaysInsideTheRoot()
		{
			// Not an escape, and worth pinning rather than assuming: the extension is always
			// appended, so ".." becomes the filename "...save" *inside* the root.
			Assert.DoesNotThrow(() => _storage.ExistsAsync(".."));
		}

		[Test]
		public void EmptyFileExtension_IsRejectedAtConstruction()
		{
			// Refused up front rather than left to produce "<key>." paths, because a trailing dot is
			// exactly where runtimes stop agreeing: Mono keeps it, CoreCLR strips it, and Windows
			// strips it again underneath both — so a key would resolve to one path and be stored at
			// another. The extension is also what keeps a save apart from its own .tmp and .bak.
			Assert.Throws<InvalidPathException>(() => new Storage.FileStorage(_directory, ""));
			Assert.Throws<InvalidPathException>(() => new Storage.FileStorage(_directory, "   "));
			Assert.Throws<InvalidPathException>(() => new Storage.FileStorage(_directory, "."));
		}

		[Test]
		public void ExtensionWithASeparator_IsRejected()
		{
			// Would silently move every key into a subdirectory.
			Assert.Throws<InvalidPathException>(() => new Storage.FileStorage(_directory, "a/b"));
		}

		[Test]
		public void NullFileExtension_UsesTheDefault()
		{
			// null means "unspecified", which is not the same as "none".
			using var storage = new Storage.FileStorage(_directory);

			Assert.DoesNotThrow(() => storage.ExistsAsync("slot"));
		}

		[Test]
		public void LeadingDotOnExtension_IsAccepted()
		{
			// ".save" and "save" are the same intent; normalising avoids "slot..save".
			using var storage = new Storage.FileStorage(_directory, ".save");

			Assert.DoesNotThrow(() => storage.ExistsAsync("slot"));
		}

		[Test]
		public void SiblingDirectorySharingAPrefix_IsRejected()
		{
			// "<root>2/x" starts with "<root>" as a string but is a different directory. This is
			// what the trailing separator on the stored root is for.
			var sibling = new Storage.FileStorage(_directory + "-other");

			try
			{
				Assert.Throws<InvalidPathException>(() => sibling.ExistsAsync("../" +
					Path.GetFileName(_directory) + "/stolen"));
			}
			finally
			{
				sibling.Dispose();
			}
		}

		[Test]
		public void EmptyKey_IsRejected()
		{
			Assert.Throws<InvalidPathException>(() => _storage.ExistsAsync(""));
			Assert.Throws<InvalidPathException>(() => _storage.ExistsAsync(null));
		}

		#endregion

		[UnityTest]
		public IEnumerator WriteRead_RoundTrips() => AsyncTest.Run(async () =>
		{
			var data = Bytes(1, 2, 3, 4, 5);

			try
			{
				await _storage.WriteAsync("slot", data);
			}
			finally
			{
				data.Dispose();
			}

			var read = await _storage.TryReadAsync("slot", Allocator.Persistent);
			
			try
			{
				Assert.IsTrue(read.Found);
				CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4, 5 }, read.Data.ToArray());
			}
			finally
			{
				read.Data.Dispose();
			}
		});

		/// <summary>
		/// Load, save, load: every read after a rewrite must see the bytes just written, whether the new
		/// save is longer or shorter than the one the previous read saw.
		/// </summary>
		[UnityTest]
		public IEnumerator Read_AfterTheSlotWasRewritten_ReturnsTheNewBytes() => AsyncTest.Run(async () =>
		{
			var versions = new[]
			{
				new byte[] { 1, 2, 3 },
				new byte[] { 4, 5, 6, 7, 8, 9, 10, 11 },
				new byte[] { 12, 13 },
				new byte[] { 14, 15, 16, 17 },
			};

			foreach (var version in versions)
			{
				var data = new NativeArray<byte>(version, Allocator.Persistent);
				try
				{
					await _storage.WriteAsync("slot", data);
				}
				finally
				{
					data.Dispose();
				}

				using var read = await _storage.TryReadAsync("slot", Allocator.Persistent);
				Assert.IsTrue(read.Found);
				CollectionAssert.AreEqual(version, read.Data.ToArray());
			}
		});

		[UnityTest]
		public IEnumerator TryRead_MissingKey_NotFound() => AsyncTest.Run(async () =>
		{
			var read = await _storage.TryReadAsync("missing", Allocator.Persistent);
			Assert.IsFalse(read.Found);
			Assert.IsFalse(await _storage.ExistsAsync("missing"));
		});

		[UnityTest]
		public IEnumerator StaleBak_DoesNotBrickTheSlot() => AsyncTest.Run(async () =>
		{
			var first = Bytes(1);
			try { await _storage.WriteAsync("slot", first); }
			finally { first.Dispose(); }

			// Simulate a crash that left a stale .bak behind.
			var path = Path.Combine(_directory, "slot.save");
			File.WriteAllBytes(path + ".bak", new byte[] { 9, 9 });

			var second = Bytes(2, 2);
			try { await _storage.WriteAsync("slot", second); }
			finally { second.Dispose(); }

			var read = await _storage.TryReadAsync("slot", Allocator.Persistent);
			try
			{
				Assert.IsTrue(read.Found);
				CollectionAssert.AreEqual(new byte[] { 2, 2 }, read.Data.ToArray());
			}
			finally
			{
				read.Data.Dispose();
			}
		});

		[UnityTest]
		public IEnumerator BakRestore_RecoversAfterLostMainFile() => AsyncTest.Run(async () =>
		{
			var data = Bytes(7, 7, 7);
			try { await _storage.WriteAsync("slot", data); }
			finally { data.Dispose(); }

			// Simulate a crash between the two moves: main file gone, .bak intact.
			var path = Path.Combine(_directory, "slot.save");
			File.Move(path, path + ".bak");

			var read = await _storage.TryReadAsync("slot", Allocator.Persistent);
			try
			{
				Assert.IsTrue(read.Found, ".bak must be restored transparently.");
				CollectionAssert.AreEqual(new byte[] { 7, 7, 7 }, read.Data.ToArray());
			}
			finally
			{
				read.Data.Dispose();
			}
		});

		[UnityTest]
		public IEnumerator EndToEnd_SaveManagerOverFileStorage() => AsyncTest.Run(async () =>
		{
			using var manager = new SaveManager(new UnityJsonSerializer(), new SingleFileSaveLayout(_storage));
			var store = new ShardStore();
			store.Add(new TestShard(Guid.NewGuid(), 123, "file"));

			await manager.SaveAsync("slot", store);
			Assert.IsTrue(await manager.ExistsAsync("slot"));

			var loaded = (await manager.LoadAsync("slot")).AsShardStore();
			Assert.AreEqual(1, loaded.Count);
			Assert.AreEqual(123, ((TestShard)loaded[0]).value);

			await manager.DeleteAsync("slot");
			Assert.IsFalse(await manager.ExistsAsync("slot"));
		});
	}
}
