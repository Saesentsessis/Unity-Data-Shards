using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Saesentsessis.Persistence.Core;
using UnityEngine;
using Debug = UnityEngine.Debug;
#if PERSISTENCE_HAS_UNITASK
using TaskType = Cysharp.Threading.Tasks.UniTask;
#else
using TaskType = System.Threading.Tasks.Task;
#endif

namespace Saesentsessis.Persistence.Samples.Demo
{
	/// <summary>
	/// A tiny game with a save menu: earn gold, buy items, save under any name, load, undo, delete. The saving is in
	/// <see cref="GameSaves"/>; this is the screen around it.
	/// </summary>
	/// <remarks>
	/// Drawn with IMGUI so that the sample needs no other package. IMGUI allocates every frame; don't build a game's
	/// real menu with it.
	/// </remarks>
	public sealed class SaveDemo : MonoBehaviour
	{
		private const float ReferenceSize = 480f;
		private const int MineReward = 10;

		// Name and price, in the order of the buttons.
		private static readonly (string Name, int Price)[] Shop = { ("Potion", 15), ("Sword", 40), ("Map", 25) };

		[Tooltip("On: one file per shard, and a save writes the changed ones. Off: one file per save.")]
		[SerializeField] private bool multiFile;

		[Tooltip("Compress the files with Deflate.")]
		[SerializeField] private bool compress;

		private readonly List<SaveEntry> _entries = new();

		private GameSaves _saves;
		private GameState _state;
		private string _newName = "My first save";
		private string _currentSlot;
		private string _status = string.Empty;
		private Vector2 _scroll;
		private bool _isBusy;

		private static string Describe(in SaveEntry entry)
		{
			string summary = entry.Summary is { } known
				? $"level {known.Level}, {known.Gold} gold, {known.ItemCount} items"
				: "no summary";

			return $"{summary}, saved {entry.ModifiedUtc.ToLocalTime():g}";
		}

		/// <summary>Where this configuration's saves go: another layout or compression can't read them.</summary>
		public string RootDirectory => Path.Combine(Application.persistentDataPath, "SaveDemo",
			(multiFile ? "multi-file" : "single-file") + (compress ? "-compressed" : string.Empty));

		private void Awake()
		{
			_saves = new GameSaves(RootDirectory, multiFile, compress);
			_state = new GameState();
		}

		private void Start()
			=> Run("Welcome! Mine some gold, then save.", static (demo, _) => demo.RefreshAsync(), null);

		private void OnGUI()
		{
			// Buttons of a readable size on any screen, inside the notch.
			Rect safe = Screen.safeArea;
			float scale = Mathf.Max(1f, Mathf.Min(safe.width, safe.height) / ReferenceSize);
			GUI.matrix = Matrix4x4.TRS(new Vector3(safe.x, Screen.height - safe.yMax), Quaternion.identity,
				new Vector3(scale, scale, 1f));

			float width = safe.width / scale;
			float height = safe.height / scale;
			bool isWide = width > height;

			GUILayout.BeginArea(new Rect(10f, 10f, width - 20f, height - 20f));

			// Nothing may change the shards while they are being saved, and the calls run one at a time.
			GUI.enabled = _isBusy == false;

			if (isWide)
				GUILayout.BeginHorizontal();

			GUILayout.BeginVertical(GUI.skin.box, GUILayout.MaxWidth(isWide ? width * 0.4f : width));
			DrawGame();
			GUILayout.EndVertical();

			GUILayout.BeginVertical(GUI.skin.box);
			DrawSaves();
			GUILayout.EndVertical();

			if (isWide)
				GUILayout.EndHorizontal();

			GUI.enabled = true;
			GUILayout.Label(_status);
			GUILayout.EndArea();
		}

		private void OnDestroy()
		{
			// A save still running finishes first: the manager releases its memory after the last one.
			_saves?.Dispose();
			_saves = null;
		}

		private void DrawGame()
		{
			HeroShard hero = _state.Hero;
			GUILayout.Label($"Hero: level {hero.Level}, {hero.Gold} gold");

			if (GUILayout.Button($"Mine gold (+{MineReward})"))
				hero.Earn(MineReward);

			if (GUILayout.Button($"Level up ({hero.NextLevelCost} gold)") && hero.TryLevelUp() == false)
				_status = "Not enough gold.";

			foreach ((string item, int price) in Shop)
			{
				if (GUILayout.Button($"Buy: {item} ({price} gold)") == false)
					continue;

				if (hero.TrySpend(price))
					_state.Inventory.Add(item);
				else
					_status = "Not enough gold.";
			}

			GUILayout.Space(8f);
			GUILayout.Label(_state.Inventory.Items.Count == 0 ? "Inventory: empty" : "Inventory:");

			foreach (ItemStack stack in _state.Inventory.Items)
				GUILayout.Label($"  {stack.name} x{stack.count}");

			GUILayout.Space(8f);

			if (GUILayout.Button("New game"))
			{
				_state = new GameState();
				_currentSlot = null;
				_status = "New game. Saves are untouched.";
			}
		}

		private void DrawSaves()
		{
			GUILayout.BeginHorizontal();
			_newName = GUILayout.TextField(_newName, 40);

			if (GUILayout.Button("Save as", GUILayout.Width(80f)))
				SaveAs(_newName);

			GUILayout.EndHorizontal();

			GUILayout.Label(_entries.Count == 0 ? "No saves yet." : "Saves:");
			_scroll = GUILayout.BeginScrollView(_scroll);

			foreach (SaveEntry entry in _entries)
			{
				GUILayout.BeginVertical(GUI.skin.box);
				GUILayout.Label($"{(entry.Slot == _currentSlot ? "> " : string.Empty)}{entry.Name}\n{Describe(entry)}");
				GUILayout.BeginHorizontal();

				if (GUILayout.Button("Save"))
					Save(entry.Slot);

				if (GUILayout.Button("Load"))
					Load(entry.Slot);

				if (GUILayout.Button("Undo save"))
					Undo(entry.Slot);

				if (GUILayout.Button("Delete"))
					Delete(entry.Slot);

				GUILayout.EndHorizontal();
				GUILayout.EndVertical();
			}

			GUILayout.EndScrollView();
		}

		private void SaveAs(string playerName)
		{
			if (SlotName.TryCreate(playerName, out string slot, out SlotNameError error) == false)
			{
				_status = $"That name can't be used: {error}.";
				return;
			}

			foreach (SaveEntry entry in _entries)
			{
				if (entry.Slot != slot)
					continue;

				_status = $"'{playerName}' exists. Use its Save button to write over it.";
				return;
			}

			Save(slot);
		}

		private void Save(string slot) => Run("Saved.", static async (demo, slot) =>
		{
			await demo._saves.SaveAsync(slot, demo._state);
			demo._currentSlot = slot;
			await demo.RefreshAsync();
		}, slot);

		private void Undo(string slot) => Run("The save before is back.", static async (demo, slot) =>
		{
			await demo._saves.RestorePreviousAsync(slot);
			await demo.LoadAsync(slot);
			await demo.RefreshAsync();
		}, slot);

		private void Delete(string slot) => Run("Deleted.", static async (demo, slot) =>
		{
			await demo._saves.DeleteAsync(slot);

			if (demo._currentSlot == slot)
				demo._currentSlot = null;

			await demo.RefreshAsync();
		}, slot);

		private void Load(string slot) => Run("Loaded.", static (demo, slot) => demo.LoadAsync(slot), slot);

		private async TaskType LoadAsync(string slot)
		{
			LoadResult result = await _saves.LoadAsync(slot);

			switch (result.Status)
			{
				case LoadStatus.Loaded:
					_state = new GameState(result.Shards.AsShardStore());
					_currentSlot = slot;
					break;

				case LoadStatus.Corrupted:
					throw new InvalidOperationException(
						"The save is damaged. Undo save brings the one before it back.", result.Exception);

				case LoadStatus.UnsupportedVersion:
					throw new InvalidOperationException(
						"The save comes from a newer version of the game.", result.Exception);

				default:
					throw new InvalidOperationException(
						$"The save can't be loaded: {result.Status}.", result.Exception);
			}
		}

		private async TaskType RefreshAsync()
		{
			if (_saves != null)
				await _saves.ListAsync(_entries);
		}

		// Runs one operation with the buttons disabled, and shows how it went.
		private async void Run(string doneMessage, Func<SaveDemo, string, TaskType> operation, string slot)
		{
			if (_isBusy)
				return;

			_isBusy = true;
			long started = Stopwatch.GetTimestamp();

			try
			{
				await operation(this, slot);
				double milliseconds = (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
				_status = slot == null ? doneMessage : $"{doneMessage} ({milliseconds:0} ms)";
			}
			catch (SaveNotFoundException)
			{
				_status = "There is no save before this one.";
			}
			catch (Exception exception)
			{
				// The scene was closed in the middle of the operation.
				if (_saves == null)
					return;

				_status = exception.Message;
				Debug.LogException(exception, this);
			}
			finally
			{
				_isBusy = false;
			}
		}
	}
}
