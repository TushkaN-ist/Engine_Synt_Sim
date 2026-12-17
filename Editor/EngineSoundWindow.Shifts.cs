using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace RpmSynth.Editor
{
    public sealed partial class EngineSoundWindow
    {
        private static readonly string[] AnalysisModes = { "Single Sweep", "Multiple Sweeps" };
        private static readonly string[] MultiTools = { "Select Range", "Correct Track", "Harmonic Pair", "Gear Shifts" };
        private static readonly Color ShiftColor = new Color(1f, .47f, .78f);

        // Only read the worker's detection result after its task completes.
        private sealed class ShiftScan { public float[] Times; }
        private ShiftScan pendingScan;
        private bool multipleSweeps, detectOnly, shiftsReady, manualShifts;
        private bool AnchorsEnabled => useRpmAnchors && !multipleSweeps;
        private readonly List<float> shiftMarkers = new List<float>();
        private float shiftPadding = MultiSweepAnalyzer.DefaultPadding;
        private int draggedShift = -1;
        private float shiftTime, shiftGrabOffset;

        private void DrawAnalysisMode()
        {
            bool next = EditorGUILayout.Popup("Analysis Mode", multipleSweeps ? 1 : 0, AnalysisModes) == 1;
            if (next == multipleSweeps) return;
            multipleSweeps = next;
            spectrumTool = SpectrumTool.Range;
            pendingPairPoint = null;
            ClearResult();
        }

        private void AnalysisSettingsChanged()
        {
            if (!manualShifts) ResetShifts();
            ClearResult();
        }

        private void ResetShifts()
        {
            shiftMarkers.Clear();
            manualShifts = shiftsReady = false;
            draggedShift = -1;
        }

        private void SetDetectedShifts(float[] times)
        {
            ResetShifts();
            foreach (float time in times) shiftMarkers.Add(from + time);
            shiftsReady = true;
            GuidesChanged();
        }

        private float[] SelectedShifts()
        {
            var times = new List<float>();
            foreach (float marker in shiftMarkers)
                if (marker > from && marker < to) times.Add(marker - from);
            return times.ToArray();
        }

        private void DrawShiftControls()
        {
            int count = 0;
            foreach (float time in shiftMarkers)
                if (time > from && time < to) count++;
            using (new EditorGUILayout.HorizontalScope())
            {
                string status = !shiftsReady ? "Automatic on analysis" : count == 0 ? "No shifts · one sweep" :
                    count == 1 ? "1 shift · 2 sweeps" : $"{count} shifts · {count + 1} sweeps";
                EditorGUILayout.LabelField(status, EditorStyles.miniLabel);
                if (GUILayout.Button(new GUIContent(shiftsReady ? "Detect Again" : "Detect Shifts",
                    "Replace the shift markers with a new scan of the selected range."), GUILayout.ExpandWidth(false)))
                    Run(() => AnalyzeSelection(true));
            }
            if (spectrumTool != SpectrumTool.Shifts)
            {
                if (count > 0) EditorGUILayout.LabelField("Use Gear Shifts to edit the pink markers and excluded intervals.", EditorStyles.wordWrappedMiniLabel);
                return;
            }
            EditorGUI.BeginChangeCheck();
            shiftPadding = EditorGUILayout.Slider(new GUIContent("Shift Padding (s)",
                "Exclude this much audio on each side of every shift marker."), shiftPadding, .02f, .6f);
            if (EditorGUI.EndChangeCheck()) GuidesChanged();
            if (shiftsReady && count == 0)
                EditorGUILayout.HelpBox("Click the spectrogram at a gear change to split this selection.", MessageType.Info);
        }

        private void EditShift(int index, float time, bool remove)
        {
            if (index >= 0) shiftMarkers.RemoveAt(index);
            if (!remove) shiftMarkers.Add(time);
            shiftMarkers.Sort();
            manualShifts = shiftsReady = true;
            GuidesChanged();
        }

        private void HandleShiftInput(Rect plot, int id, float time)
        {
            var e = Event.current;
            bool inside = plot.Contains(e.mousePosition);
            int hit = -1;
            float nearest = RangeGripRadius;
            for (int i = 0; i < shiftMarkers.Count; i++)
            {
                float t = shiftMarkers[i];
                if (t <= from || t >= to || t < viewFrom || t > viewTo) continue;
                float distance = Mathf.Abs(TimeToX(plot, t) - e.mousePosition.x);
                if (distance > nearest) continue;
                hit = i;
                nearest = distance;
            }
            if (inside && (hit >= 0 || spectrumDragging))
                EditorGUIUtility.AddCursorRect(plot, MouseCursor.ResizeHorizontal, id);
            if (e.type == EventType.MouseDown && inside && !spectrumDragging)
            {
                if (e.button == 1 && hit >= 0)
                {
                    EditShift(hit, 0, true);
                    e.Use();
                    return;
                }
                if (e.button != 0 || to - from < .8f || (hit < 0 && (time <= from || time >= to))) return;
                draggedShift = hit;
                shiftTime = hit < 0 ? time : shiftMarkers[hit];
                shiftGrabOffset = time - shiftTime;
                GUIUtility.hotControl = id;
                spectrumDragging = true;
                e.Use();
                Repaint();
            }
            if (GUIUtility.hotControl != id || !spectrumDragging) return;
            if (e.type == EventType.MouseDrag)
            {
                shiftTime = Mathf.Clamp(time - shiftGrabOffset, from + .001f, to - .001f);
                e.Use();
                Repaint();
            }
            else if (e.type == EventType.MouseUp && e.button == 0)
            {
                GUIUtility.hotControl = 0;
                spectrumDragging = false;
                EditShift(draggedShift, shiftTime, false);
                draggedShift = -1;
                e.Use();
            }
        }

        private void DrawShiftMarkers(Rect plot)
        {
            bool dragging = spectrumTool == SpectrumTool.Shifts && spectrumDragging;
            for (int i = 0; i < shiftMarkers.Count; i++)
                if (!dragging || i != draggedShift) DrawShift(plot, shiftMarkers[i], false);
            if (dragging) DrawShift(plot, shiftTime, true);
        }

        private void DrawShift(Rect plot, float time, bool active)
        {
            if (time <= from || time >= to || time + shiftPadding < viewFrom || time - shiftPadding > viewTo) return;
            float x = TimeToX(plot, time);
            float pad = shiftPadding * plot.width / (viewTo - viewFrom);
            EditorGUI.DrawRect(new Rect(x - pad, 0, 2 * pad, plot.height), new Color(.95f, .25f, .6f, .19f));
            var color = active ? Color.white : ShiftColor;
            EditorGUI.DrawRect(new Rect(x - 1.5f, 0, 3, plot.height), color);
            EditorGUI.DrawRect(new Rect(x - 7, 0, 14, 7), color);
            EditorGUI.DropShadowLabel(new Rect(Mathf.Clamp(x - 34, 0, Mathf.Max(0, plot.width - 68)), 8, 68, 18),
                $"{time:F2} s");
        }
    }
}
