using LiveSplit.Model;
using LiveSplit.Model.Comparisons;
using LiveSplit.Model.Input;
using LiveSplit.UI.Components;
using LiveSplit.Web.SRL.RaceViewers;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;

namespace LiveSplit.Options.SettingsFactories;

public class StandardSettingsFactory : ISettingsFactory
{
    public ISettings Create()
    {
        return new Settings()
        {
            HotkeyProfiles = new Dictionary<string, HotkeyProfile>()
            {
                {HotkeyProfile.DefaultHotkeyProfileName, new HotkeyProfile()
                    {
                        SplitKey = new KeyOrButton(Keys.NumPad1),
                        ResetKey = new KeyOrButton(Keys.NumPad3),
                        UndoKey = new KeyOrButton(Keys.NumPad8),
                        SkipKey = new KeyOrButton(Keys.NumPad2),
                        SwitchComparisonPrevious = new KeyOrButton(Keys.NumPad4),
                        SwitchComparisonNext = new KeyOrButton(Keys.NumPad6),
                        ToggleTransparency = null,
                        PauseKey = null,
                        ToggleGlobalHotkeys = null,
                        GlobalHotkeysEnabled = false,
                        DeactivateHotkeysForOtherPrograms = false,
                        DoubleTapPrevention = true,
                        AllowGamepadsAsHotkeys = false,
                        HotkeyDelay = 0f
                    }
                }
            },
            WarnOnReset = true,
            LastComparison = Run.PersonalBestComparisonName,
            RaceViewer = new SRLRaceViewer(),
            AgreedToSRLRules = false,
            SimpleSumOfBest = false,
            RaceProvider = [.. ComponentManager.RaceProviderFactories.Values.ToList().Select(x => x.CreateSettings())],
            RefreshRate = 40,
            ServerPort = 16834,
            ServerStartup = ServerStartupType.Off,
            ServerState = ServerStateType.Off,
            EnableDPIAwareness = Environment.OSVersion.Version.Major >= Settings.DPI_AWARENESS_OS_MIN_VERSION,
            UILanguage = string.Empty,
            TransparencySupportEnabled = true,
            CheckForUpdatesOnStartup = false,
            ComparisonGeneratorStates = new Dictionary<string, bool>()
            {
                { BestSegmentsComparisonGenerator.ComparisonName, true },
                { BestSplitTimesComparisonGenerator.ComparisonName, false },
                { AverageSegmentsComparisonGenerator.ComparisonName, true },
                { MedianSegmentsComparisonGenerator.ComparisonName, false },
                { WorstSegmentsComparisonGenerator.ComparisonName, false},
                { SegmentPercentileComparisonGenerator.ComparisonName, false },
                { PercentileComparisonGenerator.ComparisonName, false },
                { LatestRunComparisonGenerator.ComparisonName, false },
                { HCPComparisonGenerator.ComparisonName, false },
                { NoneComparisonGenerator.ComparisonName, false }
            },
            HcpHistorySize = 20,
            HcpNBestRuns = 8,
            SegmentPercentile = SegmentPercentileComparisonGenerator.DefaultPercentile
        };
    }
}
