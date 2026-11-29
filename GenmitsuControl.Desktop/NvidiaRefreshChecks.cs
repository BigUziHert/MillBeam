using System.Windows;
using System.Windows.Controls;

namespace GenmitsuControl.Desktop;

public partial class MainWindow
{
    private sealed class TestRefreshSession(NvidiaRefreshProfile.Snapshot state) : NvidiaRefreshProfile.ISession
    {
        internal NvidiaRefreshProfile.Snapshot State = state;
        internal readonly List<string> Calls = [];
        public NvidiaRefreshProfile.Snapshot Inspect() => State;
        public void CreateProfile() { Calls.Add("create"); State = State with { Associated = true, Dedicated = true }; }
        public void SetFixed() { Calls.Add("set"); State = State with { Explicit = true, Value = 4, SettingCount = State.SettingCount + 1 }; }
        public void RemoveFixed() { Calls.Add("remove setting"); State = State with { Explicit = false, Value = 0, SettingCount = State.SettingCount - 1 }; }
        public void RemoveProfile() { Calls.Add("remove profile"); State = new(true, false, false, false, false, 0, 0); }
        public void Save() => Calls.Add("save");
    }

    private async Task RunNvidiaRefreshChecksAsync(Action<bool, string> check)
    {
        var empty = new NvidiaRefreshProfile.Snapshot(true, false, false, false, false, 0, 0);
        var session = new TestRefreshSession(empty);
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8)))
        {
            async Task Until(Func<bool> condition)
            {
                while (!condition()) await Task.Delay(10, timeout.Token);
            }
            var panel = new SettingsWindow(JobViewer, _settingsPath, () => NvidiaRefreshProfile.Classify(session.Inspect()), enable =>
            {
                NvidiaRefreshProfile.Apply(session, enable);
                return NvidiaRefreshProfile.Classify(session.Inspect());
            })
            { Owner = this };
            try
            {
                panel.Show();
                await Until(() => panel.NvidiaRefreshPanel.IsVisible);
                check(session.Calls.Count == 0 && panel.NvidiaRefreshButton.IsEnabled, "Opening the NVIDIA refresh control only reads the profile.");
                panel.NvidiaRefreshButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Until(() => panel.NvidiaRefreshButton.IsEnabled);
                check(session.Calls.SequenceEqual(["create", "set", "save"]) &&
                      panel.NvidiaRefreshDetail.Text.Contains("Restart MillBeam"),
                      "Enabling fixed refresh saves one dedicated app override and shows the restart instruction.");
                panel.NvidiaRefreshButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Until(() => panel.NvidiaRefreshButton.IsEnabled);
                check(session.Calls.SequenceEqual(["create", "set", "save", "remove profile", "save"]),
                      "Restore removes the app-owned profile when it contains only the fixed refresh setting.");
            }
            finally { panel.Close(); }
        }
        var managed = empty with { Associated = true, Dedicated = true, NameInUse = true, Explicit = true, Value = 4, SettingCount = 3 };
        session = new TestRefreshSession(managed);
        NvidiaRefreshProfile.Apply(session, false);
        check(session.Calls.SequenceEqual(["remove setting", "save"]) && session.State.SettingCount == 2,
              "Restore preserves other settings added to the dedicated NVIDIA profile.");
        foreach (var blocked in new[]{ managed with { Value=2 }, managed with { Dedicated=false },
                     empty with { NameInUse=true }, empty with { Supported=false } })
        {
            session = new TestRefreshSession(blocked);
            foreach (bool enable in new[] { true, false })
            {
                try { NvidiaRefreshProfile.Apply(session, enable); }
                catch (InvalidOperationException) { }
            }
            if (session.Calls.Count != 0) throw new InvalidOperationException("A protected NVIDIA profile was modified.");
        }
        check(true, "Predefined or shared app associations, conflicting profile names and explicit custom values are preserved.");
        session = new TestRefreshSession(empty with { Value = 4 });
        NvidiaRefreshProfile.Apply(session, true);
        NvidiaRefreshProfile.Apply(session, false);
        check(session.Calls.Count == 0 && NvidiaRefreshProfile.Classify(session.Inspect()) == NvidiaRefreshMode.InheritedFixed,
              "An inherited NVIDIA fixed-refresh preference requires no override or restore.");
    }
}
