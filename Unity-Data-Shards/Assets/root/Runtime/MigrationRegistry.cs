using System;
using System.Collections.Generic;
using System.Text;
using Saesentsessis.Persistence.Buffers;
using Saesentsessis.Persistence.Core;

namespace Saesentsessis.Persistence
{
	public sealed class MigrationRegistry
	{
		// Register() cannot detect cross-type cycles (A -> B -> A); this cap turns an
		// accidental cycle into an exception instead of an infinite loop at load time.
		private const int MaxChainLength = 64;

		private readonly Dictionary<SchemaState, IShardMigration> _migrations = new();
		private ISerializer _serializer;

		public MigrationRegistry() { }
		
		public MigrationRegistry(IReadOnlyList<IShardMigration> migrations)
		{
			_migrations.EnsureCapacity(migrations.Count);

			for (var i = migrations.Count - 1; i >= 0; i--)
			{
				var migration = migrations[i];
				
				if (migration.FromTypeName == migration.ToType.FullName && migration.ToVersion <= migration.FromVersion)
					throw new ArgumentException($"Same-type migration ToVersion ({migration.ToVersion}) must be greater than FromVersion ({migration.FromVersion}).");

				var state = new SchemaState(migration.FromTypeName, migration.FromVersion);

				if (_migrations.TryAdd(state, migration) == false)
					throw new ArgumentException($"Migration already registered for {migration.FromTypeName} v{migration.FromVersion}. Branching paths are not supported.");
			}
		}

		public void Register(IShardMigration migration)
		{
			if (migration.FromTypeName == migration.ToType.FullName && migration.ToVersion <= migration.FromVersion)
				throw new ArgumentException($"Same-type migration ToVersion ({migration.ToVersion}) must be greater than FromVersion ({migration.FromVersion}).");

			var state = new SchemaState(migration.FromTypeName, migration.FromVersion);

			if (_migrations.TryAdd(state, migration) == false)
				throw new ArgumentException($"Migration already registered for {migration.FromTypeName} v{migration.FromVersion}. Branching paths are not supported.");

			// If the serializer is already known (registry reached a SaveManager before this
			// late registration), bind it now; otherwise BindSerializer will pick it up later.
			if (_serializer != null && migration is ISerializerAware aware)
				aware.BindSerializer(_serializer);
		}

		/// <summary>
		/// Supplies the active serializer to every registered <see cref="ISerializerAware"/>
		/// migration (e.g. <see cref="TypedShardMigration{TOld,TNew}"/>). Called by
		/// <see cref="SaveManager"/> at construction; made order-independent by also binding
		/// from <see cref="Register"/> once the serializer is known.
		/// </summary>
		internal void BindSerializer(ISerializer serializer)
		{
			_serializer = serializer;

			foreach (var migration in _migrations.Values)
			{
				if (migration is ISerializerAware aware)
					aware.BindSerializer(serializer);
			}
		}

		/// <summary>
		/// Checks every registered chain against the shard types as they are now. Called by
		/// <see cref="MigrationRegistryBuilder.Build"/> and by the <see cref="SaveManager"/> constructor;
		/// call it yourself after registering steps one by one with <see cref="Register"/> once the set
		/// is complete (a half-registered chain has gaps by nature, so <see cref="Register"/> can't check).
		/// </summary>
		/// <remarks>
		/// <para>
		/// <b>Removed, with one warning:</b> a step that starts at or above its own type's current
		/// <c>[ShardSchema]</c> version (<c>Player v3 -> v4</c> while <c>Player</c> is at v3). No save of
		/// the current build can reach it, and running it would produce data newer than the class.
		/// Only same-type steps can be recognised this way: an old type name that no longer resolves is
		/// exactly what a migration is for.
		/// </para>
		/// <para>
		/// <b>Thrown, all at once:</b> a chain that stops below its final type's current version (a gap),
		/// one that steps past it (an overshoot: data at the start could never become current data), a
		/// cycle, and a step whose target type is not an <see cref="IDataShard"/>.
		/// </para>
		/// </remarks>
		/// <exception cref="InvalidOperationException">The registry holds a broken chain.</exception>
		public void Validate()
		{
			RemoveFutureSteps();

			var problems = new SortedSet<string>(StringComparer.Ordinal);
			var visited = new HashSet<SchemaState>();
			var path = new List<SchemaState>();

			foreach (var start in _migrations.Keys)
			{
				visited.Clear();
				path.Clear();

				var state = start;

				while (true)
				{
					var migration = _migrations[state];

					if (visited.Add(state) == false)
					{
						problems.Add("Cycle: " + DescribeCycle(path, state));
						break;
					}

					path.Add(state);

					if (typeof(IDataShard).IsAssignableFrom(migration.ToType) == false || migration.ToType.IsValueType)
					{
						problems.Add($"{Describe(state)} -> {migration.ToType.FullName} v{migration.ToVersion}: the target type is not an IDataShard class.");
						break;
					}

					int current;

					try
					{
						current = ShardSchemaHelper.GetVersion(migration.ToType);
					}
					catch (InvalidOperationException exception)
					{
						problems.Add(exception.Message);
						break;
					}

					if (migration.ToVersion == current)
						break;

					if (migration.ToVersion > current)
					{
						problems.Add($"Overshoot: {Describe(state)} -> {migration.ToType.FullName} v{migration.ToVersion} goes past the current " +
							$"v{current}, so data at {Describe(state)} can never become current data.");
						break;
					}

					var next = new SchemaState(migration.ToType.FullName, migration.ToVersion);

					if (_migrations.ContainsKey(next) == false)
					{
						problems.Add($"Gap: no migration from {Describe(next)}, so the chain stops below the current v{current} of " +
							$"{migration.ToType.FullName}.");
						break;
					}

					state = next;
				}
			}

			if (problems.Count == 0)
				return;

			var message = new StringBuilder("The migration registry holds broken chains:");

			foreach (var problem in problems)
				message.Append("\n - ").Append(problem);

			throw new InvalidOperationException(message.ToString());
		}

		private void RemoveFutureSteps()
		{
			List<SchemaState> future = null;

			foreach (var pair in _migrations)
			{
				var migration = pair.Value;

				if (migration.FromTypeName != migration.ToType.FullName || typeof(IDataShard).IsAssignableFrom(migration.ToType) == false)
					continue;

				int current;

				try
				{
					current = ShardSchemaHelper.GetVersion(migration.ToType);
				}
				catch (InvalidOperationException)
				{
					continue; // Reported by the chain walk.
				}

				if (migration.FromVersion >= current)
					(future ??= new List<SchemaState>()).Add(pair.Key);
			}

			if (future == null)
				return;

			var message = new StringBuilder("[MigrationRegistry] Ignoring migrations that start at or above their type's current [ShardSchema] version (no save of this build can reach them):");

			foreach (var state in future)
			{
				var migration = _migrations[state];
				message.Append($"\n - {Describe(state)} -> v{migration.ToVersion} (current v{ShardSchemaHelper.GetVersion(migration.ToType)})");
				_migrations.Remove(state);
			}

			UnityEngine.Debug.LogWarning(message.ToString());
		}

		private static string Describe(SchemaState state) => $"{state.TypeName} v{state.Version}";

		private static string DescribeCycle(List<SchemaState> path, SchemaState repeated)
		{
			// Starting from the repeated state lists the cycle the same way whichever chain ran into it.
			var start = path.IndexOf(repeated);
			var members = new List<string>();

			for (var i = start; i < path.Count; i++)
				members.Add(Describe(path[i]));

			var first = members.IndexOf(Min(members));
			var ordered = new StringBuilder();

			for (var i = 0; i < members.Count; i++)
				ordered.Append(members[(first + i) % members.Count]).Append(" -> ");

			return ordered.Append(members[first]).ToString();
		}

		private static string Min(List<string> values)
		{
			var min = values[0];

			foreach (var value in values)
				if (string.CompareOrdinal(value, min) < 0)
					min = value;

			return min;
		}

		/// <summary>True if a migration chain starts at the given stored state.</summary>
		public bool HasMigration(string typeName, int version)
			=> _migrations.ContainsKey(new SchemaState(typeName, version));

		/// <summary>
		/// Runs the migration chain on raw blob bytes, ping-ponging between two pooled
		/// buffers (one live copy at a time). Returns the writer holding the final bytes —
		/// the caller deserializes from <c>WrittenSpan</c> as <paramref name="finalType"/>
		/// and MUST dispose the writer. Only call after <see cref="HasMigration"/> is true.
		/// </summary>
		public PooledArrayBufferWriter MigrateToLatest(ReadOnlySpan<byte> blob, string typeName, int storedVersion, out Type finalType)
		{
			PooledArrayBufferWriter frontBuffer = null, backBuffer = null;
			var current = blob;
			finalType = null;
			var name = typeName;
			var version = storedVersion;
			var steps = 0;

			try
			{
				while (_migrations.TryGetValue(new SchemaState(name, version), out var migration))
				{
					if (++steps > MaxChainLength)
						throw new InvalidOperationException(
							$"Migration chain starting at {typeName} v{storedVersion} exceeded {MaxChainLength} steps — registered migrations likely form a cycle.");

					frontBuffer ??= new PooledArrayBufferWriter(current.Length + 64);
					frontBuffer.Clear();
					migration.Migrate(current, frontBuffer);

					finalType = migration.ToType;
					name = finalType.FullName;
					version = migration.ToVersion;
					current = frontBuffer.WrittenSpan;

					// The next step writes into the other buffer while reading this one.
					(frontBuffer, backBuffer) = (backBuffer, frontBuffer);
				}

				if (finalType == null)
					throw new InvalidOperationException($"No migration registered for {typeName} v{storedVersion}.");

				var targetVersion = ShardSchemaHelper.GetVersion(finalType);

				if (version < targetVersion)
					throw new InvalidOperationException($"Migration chain is broken. Reached {finalType.Name} v{version}, but schema requires v{targetVersion}.");

				if (version > targetVersion)
					throw new InvalidOperationException($"Data version ({version}) exceeds schema version ({targetVersion}) for {finalType.Name}.");

				// After the final swap the result lives in 'back'; 'front' is scratch.
				frontBuffer?.Dispose();
				return backBuffer;
			}
			catch
			{
				frontBuffer?.Dispose();
				backBuffer?.Dispose();
				throw;
			}
		}
	}
}
