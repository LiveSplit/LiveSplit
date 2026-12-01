using LiveSplit.Model;
using LiveSplit.Model.Input;
using LiveSplit.Web.SRL;
using System;
using System.Collections.Generic;

namespace LiveSplit.Options;

public interface ISettings : ICloneable
{
    IDictionary<string, HotkeyProfile> HotkeyProfiles { get; set; }
    IList<RecentSplitsFile> RecentSplits { get; set; }
    IList<string> RecentLayouts { get; set; }
    string LastComparison { get; set; }

    int HcpHistorySize { get; set; }
    int HcpNBestRuns { get; set; }
    double SegmentPercentile { get; set; }
    bool WarnOnReset { get; set; }
    bool SimpleSumOfBest { get; set; }
    int RefreshRate { get; set; }
    int ServerPort { get; set; }
    ServerStartupType ServerStartup { get; set; }
    ServerStateType ServerState { get; set; }
    IRaceViewer RaceViewer { get; set; }
    IList<RaceProviderSettings> RaceProvider { get; set; }

    IList<string> ActiveAutoSplitters { get; set; }
    IDictionary<string, bool> ComparisonGeneratorStates { get; set; }

    bool AgreedToSRLRules { get; set; }

    void AddToRecentSplits(string path, IRun run, TimingMethod lastTimingMethod, string lastHotkeyProfile);
    void AddToRecentLayouts(string path);
    void RegisterHotkeys(CompositeHook hook, string hotkeyProfileName);
    void UnregisterAllHotkeys(CompositeHook hook);

    // Deprecated properties
    KeyOrButton SplitKey { get; set; }
    KeyOrButton ResetKey { get; set; }
    KeyOrButton SkipKey { get; set; }
    KeyOrButton UndoKey { get; set; }
    KeyOrButton PauseKey { get; set; }
    KeyOrButton ToggleGlobalHotkeys { get; set; }
    KeyOrButton SwitchComparisonPrevious { get; set; }
    KeyOrButton SwitchComparisonNext { get; set; }
    float HotkeyDelay { get; set; }
    bool GlobalHotkeysEnabled { get; set; }
    bool DeactivateHotkeysForOtherPrograms { get; set; }
    bool DoubleTapPrevention { get; set; }
    bool EnableDPIAwareness { get; set; }
    string UILanguage { get; set; }
    int? WindowX { get; set; }
    int? WindowY { get; set; }
    bool TransparencySupportEnabled { get; set; }
    bool CheckForUpdatesOnStartup { get; set; }
}
