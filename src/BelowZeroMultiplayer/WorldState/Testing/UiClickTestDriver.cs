#if BZM_E2E
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace BelowZeroMultiplayer
{
    /// <summary>
    /// E2E-only UGUI driver. It raycasts real active controls and invokes the
    /// normal pointer-click handlers, covering layout hit testing and button
    /// wiring without relying on OS-level synthetic mouse events.
    /// </summary>
    internal sealed class UiClickTestDriver
    {
        private readonly LobbyUI _ui;
        private readonly string[] _steps;
        private readonly string _reportPath;
        private readonly float _timeout;
        private int _index;
        private int _settleFrames;
        private float _stepStarted;
        private bool _started;
        private bool _done;
        private string _error = "";
        private readonly List<string> _log = new List<string>();

        private UiClickTestDriver(LobbyUI ui, string script, string reportPath)
        {
            _ui = ui;
            _steps = script.Split(new[] { ';' },
                StringSplitOptions.RemoveEmptyEntries);
            _reportPath = reportPath;
            float parsed;
            _timeout = float.TryParse(
                Environment.GetEnvironmentVariable("BZM_E2E_UI_TIMEOUT"),
                NumberStyles.Float, CultureInfo.InvariantCulture, out parsed)
                ? Math.Max(2f, parsed) : 12f;
            _stepStarted = Time.unscaledTime;
        }

        public static UiClickTestDriver Create(LobbyUI ui)
        {
            string script = Environment.GetEnvironmentVariable("BZM_E2E_UI_SCRIPT");
            if (ui == null || string.IsNullOrWhiteSpace(script)) return null;
            string report = Environment.GetEnvironmentVariable("BZM_E2E_UI_REPORT");
            if (string.IsNullOrWhiteSpace(report))
                report = "/tmp/bzm-ui-click-report.json";
            UiClickTestDriver driver = new UiClickTestDriver(ui, script, report);
            Plugin.Log.LogInfo("BZM-UI-CLICK 启动步骤=" + driver._steps.Length);
            return driver;
        }

        public void Tick()
        {
            if (_done) return;
            if (!_started)
            {
                _started = true;
                _stepStarted = Time.unscaledTime;
            }
            if (_settleFrames > 0)
            {
                _settleFrames--;
                return;
            }
            if (Time.unscaledTime - _stepStarted > _timeout)
            {
                Fail("step timeout: " + (_index < _steps.Length ? _steps[_index] : "<end>"));
                return;
            }
            if (_index >= _steps.Length)
            {
                Finish();
                return;
            }

            string step = _steps[_index].Trim();
            if (step.Length == 0)
            {
                Advance();
                return;
            }
            if (step == "open")
            {
                _ui.SetOpen(true);
                _log.Add("open ok");
                Advance(2);
                return;
            }
            if (step == "close")
            {
                _ui.SetOpen(false);
                _log.Add("close ok");
                Advance(2);
                return;
            }
            if (step == "check_layout")
            {
                string layoutError = CheckLayout();
                if (layoutError != null) { Fail(layoutError); return; }
                _log.Add("check_layout ok");
                Advance(1);
                return;
            }
            if (step == "wait_main_menu")
            {
                if (Player.main == null && uGUI_MainMenu.main != null)
                {
                    _log.Add("wait_main_menu ok");
                    Advance(1);
                }
                return;
            }
            if (step.StartsWith("wait_seconds:", StringComparison.Ordinal))
            {
                float seconds;
                if (!float.TryParse(step.Substring("wait_seconds:".Length),
                        NumberStyles.Float, CultureInfo.InvariantCulture, out seconds))
                {
                    Fail("invalid wait_seconds: " + step);
                    return;
                }
                if (seconds <= 0f)
                {
                    Advance();
                    return;
                }
                _steps[_index] = "wait_seconds:" +
                    (seconds - Time.unscaledDeltaTime).ToString(
                        "R", CultureInfo.InvariantCulture);
                return;
            }
            if (step.StartsWith("wait_text:", StringComparison.Ordinal))
            {
                string wanted = step.Substring("wait_text:".Length);
                if (!HasActiveText(wanted)) return;
                _log.Add("wait_text ok: " + wanted);
                Advance(1);
                return;
            }
            if (step.StartsWith("wait_button:", StringComparison.Ordinal))
            {
                string wanted = step.Substring("wait_button:".Length);
                if (FindButton(wanted, false) == null) return;
                _log.Add("wait_button ok: " + wanted);
                Advance(1);
                return;
            }
            if (step.StartsWith("click:", StringComparison.Ordinal))
            {
                string label = step.Substring("click:".Length);
                Button button = FindButton(label, false);
                if (button == null) return;
                string clickError = ClickButton(button, label);
                if (clickError != null) { Fail(clickError); return; }
                Advance(2);
                return;
            }
            if (step.StartsWith("click_contains:", StringComparison.Ordinal))
            {
                string label = step.Substring("click_contains:".Length);
                Button button = FindButton(label, true);
                if (button == null) return;
                string clickError = ClickButton(button, "contains:" + label);
                if (clickError != null) { Fail(clickError); return; }
                Advance(2);
                return;
            }
            if (step.StartsWith("input:", StringComparison.Ordinal))
            {
                string spec = step.Substring("input:".Length);
                int split = spec.IndexOf('|');
                if (split <= 0)
                {
                    Fail("input needs placeholder|value: " + step);
                    return;
                }
                string placeholder = spec.Substring(0, split);
                string value = spec.Substring(split + 1);
                InputField field = FindInput(placeholder);
                if (field == null) return;
                field.text = value;
                field.onEndEdit.Invoke(value);
                _log.Add("input ok: " + placeholder + "=" + value);
                Advance(2);
                return;
            }
            if (step.StartsWith("wait_input:", StringComparison.Ordinal))
            {
                string placeholder = step.Substring("wait_input:".Length);
                if (FindInput(placeholder) == null) return;
                _log.Add("wait_input ok: " + placeholder);
                Advance(1);
                return;
            }
            if (step.StartsWith("screenshot:", StringComparison.Ordinal))
            {
                string path = step.Substring("screenshot:".Length);
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                ScreenCapture.CaptureScreenshot(path);
                _log.Add("screenshot " + path);
                Advance(3);
                return;
            }
            Fail("unknown step: " + step);
        }

        private void Advance(int settleFrames = 1)
        {
            _index++;
            _stepStarted = Time.unscaledTime;
            _settleFrames = settleFrames;
        }

        private string ClickButton(Button button, string label)
        {
            GraphicRaycaster raycaster = _ui.GetComponent<GraphicRaycaster>();
            EventSystem events = EventSystem.current;
            if (raycaster == null || events == null)
                return "UGUI event system unavailable for " + label;

            RectTransform rect = (RectTransform)button.transform;
            Vector3 world = rect.TransformPoint(rect.rect.center);
            Canvas canvas = _ui.GetComponent<Canvas>();
            Vector2 screen = RectTransformUtility.WorldToScreenPoint(
                canvas != null && canvas.renderMode != RenderMode.ScreenSpaceOverlay
                    ? canvas.worldCamera : null, world);
            PointerEventData pointer = new PointerEventData(events) { position = screen };
            List<RaycastResult> hits = new List<RaycastResult>();
            raycaster.Raycast(pointer, hits);
            if (hits.Count == 0)
                return "click blocked: no raycast hit for " + label +
                    " at " + screen.x.ToString("F1", CultureInfo.InvariantCulture) +
                    "," + screen.y.ToString("F1", CultureInfo.InvariantCulture);
            GameObject hit = hits[0].gameObject;
            if (hit == null ||
                (hit != button.gameObject && !hit.transform.IsChildOf(button.transform)))
            {
                string hitName = hit != null ? LabelOf(hit.transform) : "<null>";
                return "click blocked for " + label + " by " + hitName;
            }
            ExecuteEvents.ExecuteHierarchy(
                button.gameObject, pointer, ExecuteEvents.pointerClickHandler);
            _log.Add("click ok: " + label + " -> " + LabelOf(hit.transform));
            return null;
        }

        private string CheckLayout()
        {
            List<RectTransform> controls = ActiveControls();
            int pixelW = Screen.width;
            int pixelH = Screen.height;
            for (int i = 0; i < controls.Count; i++)
            {
                Rect a = ScreenRect(controls[i]);
                if (a.width <= 0f || a.height <= 0f) continue;
                for (int j = i + 1; j < controls.Count; j++)
                {
                    RectTransform aRt = controls[i], bRt = controls[j];
                    if (aRt.IsChildOf(bRt) || bRt.IsChildOf(aRt)) continue;
                    bool aInput = aRt.GetComponent<InputField>() != null;
                    bool bInput = bRt.GetComponent<InputField>() != null;
                    // Tight search bars intentionally let the adjacent button
                    // sit on the input's transparent right padding. Click tests
                    // below still verify the button wins the real raycast.
                    if (aInput != bInput) continue;
                    Rect b = ScreenRect(bRt);
                    float overlapW = Math.Min(a.xMax, b.xMax) - Math.Max(a.xMin, b.xMin);
                    float overlapH = Math.Min(a.yMax, b.yMax) - Math.Max(a.yMin, b.yMin);
                    if (overlapW > 3f && overlapH > 3f)
                    {
                        return "control overlap: " + LabelOf(aRt) +
                            " <> " + LabelOf(bRt) + " " +
                            overlapW.ToString("F1", CultureInfo.InvariantCulture) + "x" +
                            overlapH.ToString("F1", CultureInfo.InvariantCulture) +
                            " in " + pixelW + "x" + pixelH;
                    }
                }
            }
            return null;
        }

        private List<RectTransform> ActiveControls()
        {
            List<RectTransform> result = new List<RectTransform>();
            Button[] buttons = Resources.FindObjectsOfTypeAll<Button>();
            for (int i = 0; i < buttons.Length; i++)
            {
                Button b = buttons[i];
                if (b == null || !b.gameObject.activeInHierarchy ||
                    !b.transform.IsChildOf(_ui.transform)) continue;
                result.Add((RectTransform)b.transform);
            }
            InputField[] inputs = Resources.FindObjectsOfTypeAll<InputField>();
            for (int i = 0; i < inputs.Length; i++)
            {
                InputField input = inputs[i];
                if (input == null || !input.gameObject.activeInHierarchy ||
                    !input.transform.IsChildOf(_ui.transform)) continue;
                result.Add((RectTransform)input.transform);
            }
            return result;
        }

        private static Rect ScreenRect(RectTransform rect)
        {
            Vector3[] corners = new Vector3[4];
            rect.GetWorldCorners(corners);
            Vector2 min = RectTransformUtility.WorldToScreenPoint(null, corners[0]);
            Vector2 max = RectTransformUtility.WorldToScreenPoint(null, corners[2]);
            return Rect.MinMaxRect(
                Math.Min(min.x, max.x), Math.Min(min.y, max.y),
                Math.Max(min.x, max.x), Math.Max(min.y, max.y));
        }

        private Button FindButton(string label, bool contains)
        {
            Button[] buttons = Resources.FindObjectsOfTypeAll<Button>();
            for (int i = 0; i < buttons.Length; i++)
            {
                Button b = buttons[i];
                if (b == null || !b.gameObject.activeInHierarchy ||
                    !b.transform.IsChildOf(_ui.transform)) continue;
                string text = ButtonLabel(b);
                if (text.Length == 0) continue;
                if (contains
                    ? text.IndexOf(label, StringComparison.OrdinalIgnoreCase) >= 0
                    : string.Equals(text, label, StringComparison.OrdinalIgnoreCase))
                    return b;
            }
            return null;
        }

        private InputField FindInput(string placeholder)
        {
            InputField[] inputs = Resources.FindObjectsOfTypeAll<InputField>();
            for (int i = 0; i < inputs.Length; i++)
            {
                InputField input = inputs[i];
                if (input == null || !input.gameObject.activeInHierarchy ||
                    !input.transform.IsChildOf(_ui.transform)) continue;
                Text ph = input.placeholder as Text;
                if (ph != null && ph.text.IndexOf(
                        placeholder, StringComparison.OrdinalIgnoreCase) >= 0)
                    return input;
            }
            return null;
        }

        private bool HasActiveText(string wanted)
        {
            Text[] texts = Resources.FindObjectsOfTypeAll<Text>();
            for (int i = 0; i < texts.Length; i++)
            {
                Text text = texts[i];
                if (text == null || !text.gameObject.activeInHierarchy ||
                    !text.transform.IsChildOf(_ui.transform)) continue;
                if (text.text.IndexOf(wanted, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        private static string ButtonLabel(Button button)
        {
            Text text = button.GetComponentInChildren<Text>(true);
            return text != null ? (text.text ?? "").Trim() : "";
        }

        private static string LabelOf(Transform transform)
        {
            if (transform == null) return "<null>";
            Button button = transform.GetComponentInParent<Button>();
            if (button != null)
            {
                string label = ButtonLabel(button);
                if (label.Length > 0) return label;
            }
            Text text = transform.GetComponentInChildren<Text>(true);
            if (text != null && !string.IsNullOrEmpty(text.text))
                return text.text.Length > 24 ? text.text.Substring(0, 24) : text.text;
            return transform.name;
        }

        private void Fail(string message)
        {
            if (_error.Length == 0) _error = message;
            _done = true;
            Plugin.Log.LogWarning("BZM-UI-CLICK FAIL " + message);
            WriteReport();
        }

        private void Finish()
        {
            _done = true;
            Plugin.Log.LogInfo("BZM-UI-CLICK PASS " + _log.Count + " steps");
            WriteReport();
        }

        private void WriteReport()
        {
            try
            {
                string dir = Path.GetDirectoryName(_reportPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                StringBuilder json = new StringBuilder();
                json.Append("{\n  \"ok\": ")
                    .Append(_error.Length == 0 ? "true" : "false")
                    .Append(",\n  \"error\": \"")
                    .Append(Escape(_error)).Append("\",\n  \"steps\": [");
                for (int i = 0; i < _log.Count; i++)
                {
                    if (i > 0) json.Append(", ");
                    json.Append('"').Append(Escape(_log[i])).Append('"');
                }
                json.Append("],\n  \"screen\": \"")
                    .Append(Screen.width).Append('x').Append(Screen.height)
                    .Append("\",\n  \"scene\": \"")
                    .Append(Escape(SceneManager.GetActiveScene().name))
                    .Append("\"\n}\n");
                File.WriteAllText(_reportPath, json.ToString(), Encoding.UTF8);
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("BZM-UI-CLICK 写报告失败: " + e.Message);
            }
        }

        private static string Escape(string value)
        {
            if (value == null) return "";
            return value.Replace("\\", "\\\\").Replace("\"", "\\\"")
                .Replace("\r", "").Replace("\n", "\\n");
        }
    }
}
#endif
