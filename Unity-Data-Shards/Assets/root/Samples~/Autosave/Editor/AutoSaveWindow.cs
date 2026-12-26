using System;
using System.IO;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;

namespace Saesentsessis.Persistence.Samples.Autosave.Editor
{
	/// <summary>
	/// Window/Saesentsessis/Persistence/Autosave: every <see cref="AutoSaver"/> in play mode, when its timer saves
	/// next, and for each trigger whether it is switched on and who blocks it. A blocker's button opens the line
	/// that made it.
	/// </summary>
	public sealed class AutoSaveWindow : EditorWindow
	{
		private Vector2 _scroll;

		[MenuItem("Window/Saesentsessis/Persistence/Autosave")]
		private static void Open() => GetWindow<AutoSaveWindow>("Autosave");

		private static void DrawSaver(in AutoSaver saver)
		{
			ref readonly AutoSaverState state = ref AutoSaveDiagnostics.StateOf(saver);

			EditorGUILayout.LabelField($"Slot '{saver.Slot}'", EditorStyles.boldLabel);

			using (new EditorGUI.IndentLevelScope())
			{
				EditorGUILayout.LabelField("Next timed save", DescribeTimer(saver, state));

				if (state.IsSaving)
					EditorGUILayout.LabelField("Saving now");

				for (int i = 0; i < TriggerBlockCounts.TriggerCount; i++)
					DrawTrigger(saver, state, (AutoSaveTriggers)(1 << i));
			}

			EditorGUILayout.Space();
		}

		private static string DescribeTimer(in AutoSaver saver, in AutoSaverState state)
		{
			if (saver.TryGetTimeUntilNextSave(out TimeSpan remaining))
				return $"in {remaining:hh\\:mm\\:ss}";

			return (state.Blocked & AutoSaveTriggers.Interval) != 0 ? "paused (blocked)" : "timer off";
		}

		private static void DrawTrigger(in AutoSaver saver, in AutoSaverState state, AutoSaveTriggers trigger)
		{
			int blockers = state.Blocks.CountOf(trigger);
			string status = (state.Enabled & trigger) == 0 ? "off" : blockers == 0 ? "fires" : $"blocked by {blockers}";
			EditorGUILayout.LabelField(trigger.ToString(), status);

			if (blockers == 0)
				return;

			using (new EditorGUI.IndentLevelScope())
				for (int i = 0; i < AutoSaveDiagnostics.BlockerCount; i++)
					if (AutoSaveDiagnostics.TryGetBlocker(i, out AutoSaveBlockerSource source, out AutoSaveTriggers triggers)
						&& source.SaverId == saver.Handle.Index && (triggers & trigger) != 0)
						DrawBlocker(source);
		}

		private static void DrawBlocker(in AutoSaveBlockerSource source)
		{
			var content = new GUIContent($"{source.Member} at {Path.GetFileName(source.File)}:{source.Line}", source.File);
			Rect row = EditorGUI.PrefixLabel(EditorGUILayout.GetControlRect(), new GUIContent($"\"{source.Reason}\""));

			if (GUI.Button(row, content, EditorStyles.linkLabel))
				InternalEditorUtility.OpenFileAtLineExternal(Path.GetFullPath(source.File), source.Line);
		}

		private void OnGUI()
		{
			if (EditorApplication.isPlaying == false)
			{
				EditorGUILayout.HelpBox("Autosavers exist in play mode only.", MessageType.Info);
				return;
			}

			if (AutoSaveDiagnostics.SaverCount == 0)
			{
				EditorGUILayout.HelpBox("No autosaver is running.", MessageType.Info);
				return;
			}

			_scroll = EditorGUILayout.BeginScrollView(_scroll);

			for (int i = 0; i < AutoSaveDiagnostics.SaverCount; i++)
				DrawSaver(AutoSaveDiagnostics.SaverAt(i));

			EditorGUILayout.EndScrollView();
		}

		private void OnInspectorUpdate()
		{
			if (EditorApplication.isPlaying)
				Repaint();
		}
	}
}
