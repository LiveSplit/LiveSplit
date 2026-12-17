using LiveSplit.Model;
using LiveSplit.Model.Comparisons;
using LiveSplit.Options;
using LiveSplit.UI;
using LiveSplit.UI.Components;
using LiveSplit.View;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using System.Text;
using System.Windows.Forms;
using System.Xml;
using Xunit;

namespace LiveSplit.Tests.AutoSplitterTests;

[CollectionDefinition("AutoSplitter startup", DisableParallelization = true)]
public class AutoSplitterStartupCollection;

[Collection("AutoSplitter startup")]
public class AutoSplitterStartupTests
{
    [Fact]
    public void PublishListBeforeNotifyingConsumers()
    {
        var factory = (AutoSplitterFactory)Activator.CreateInstance(typeof(AutoSplitterFactory), true);
        var splitter = new AutoSplitter();
        var splitters = new Dictionary<string, AutoSplitter> { ["test game"] = splitter };
        bool observed = false;
        EventHandler handler = (_, _) => observed = ReferenceEquals(splitters, factory.AutoSplitters)
            && ReferenceEquals(splitter, factory.Create("Test Game"));
        factory.AutoSplittersChanged += handler;

        factory.AutoSplitters = splitters;

        Assert.True(observed, "Consumers must be notified after the new list is available.");
    }

    private sealed class ListFactory : AutoSplitterFactory
    {
        public XmlDocument Response { get; } = new();
        protected override XmlDocument DownloadAutoSplitters(IProgress<AutoSplitterUpdateProgress> progress) => Response;
    }

    [Theory]
    [InlineData("<Unexpected/>")]
    [InlineData("<AutoSplitters><AutoSplitter/></AutoSplitters>")]
    [InlineData("duplicate")]
    [InlineData("valid")]
    public async Task OnlyPublishAndPersistUsableLists(string response)
    {
        const string entry = "<AutoSplitter><Games><Game>test game</Game></Games><URLs><URL>https://example.invalid/test.asl</URL></URLs><Type>Script</Type><Description>old</Description></AutoSplitter>";
        const string oldList = "<AutoSplitters>" + entry + "</AutoSplitters>";
        string originalDirectory = Environment.CurrentDirectory;
        string directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())).FullName;
        try
        {
            Environment.CurrentDirectory = directory;
            File.WriteAllText(AutoSplitterFactory.AutoSplittersXmlFile, oldList);
            File.SetLastWriteTimeUtc(AutoSplitterFactory.AutoSplittersXmlFile, DateTime.UtcNow.AddDays(-1));
            var factory = new ListFactory();
            factory.Init();
            factory.Response.LoadXml(response switch
            {
                "valid" => oldList.Replace("old", "new"),
                "duplicate" => "<AutoSplitters>" + entry + entry + "</AutoSplitters>",
                _ => response
            });
            int notifications = 0;
            factory.AutoSplittersChanged += (_, _) => notifications++;
            await factory.RefreshIfStaleAsync(null);
            var offline = new ListFactory();
            offline.Init();
            string expected = response == "valid" ? "new" : "old";
            Assert.Equal(expected, factory.Create("test game").Description);
            Assert.Equal(expected, offline.Create("test game").Description);
            Assert.Equal(response == "valid" ? 1 : 0, notifications);
            if (response != "valid")
            {
                Assert.Equal(oldList, File.ReadAllText(AutoSplitterFactory.AutoSplittersXmlFile));
            }
        }
        finally
        {
            Environment.CurrentDirectory = originalDirectory;
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void PopulateOpenEditorWhenListArrivesWithoutChangingTheGame()
    {
        OnStaThread(() =>
        {
            AutoSplitterFactory original = AutoSplitterFactory.Instance;
            var factory = (AutoSplitterFactory)Activator.CreateInstance(typeof(AutoSplitterFactory), true);
            typeof(AutoSplitterFactory).GetProperty(nameof(AutoSplitterFactory.Instance)).SetValue(null, factory);
            try
            {
                factory.AutoSplitters = null;
                var run = new Run(new StandardComparisonGeneratorsFactory()) { GameName = "Test Game" };
                run.AddSegment("Finish");
                var state = new LiveSplitState(run, null, null, null, new Settings());
                using var editor = new RunEditorDialog(state);
                state.Form = editor;
                _ = editor.Handle;
                Application.DoEvents();
                Assert.Null(run.AutoSplitter);

                var splitter = new AutoSplitter { Description = "Test description", Games = ["test game"], URLs = ["https://example.invalid/test.asl"] };
                Task.Run(() => factory.AutoSplitters = new Dictionary<string, AutoSplitter> { ["test game"] = splitter }).GetAwaiter().GetResult();
                PumpUntil(() => run.AutoSplitter != null);

                Assert.Same(splitter, run.AutoSplitter);
                var description = (Label)typeof(RunEditorDialog).GetField("lblDescription", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(editor);
                Assert.Equal("Test description", description.Text);
                Assert.False(splitter.IsActivated);
            }
            finally
            {
                typeof(AutoSplitterFactory).GetProperty(nameof(AutoSplitterFactory.Instance)).SetValue(null, original);
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RefreshOpenEditorWithoutReplacingAnActiveComponent(bool active)
    {
        OnStaThread(() =>
        {
            AutoSplitterFactory original = AutoSplitterFactory.Instance;
            var factory = new ListFactory();
            typeof(AutoSplitterFactory).GetProperty(nameof(AutoSplitterFactory.Instance)).SetValue(null, factory);
            var old = new ControlledSplitter { Games = ["game"], URLs = ["https://example.invalid/old.asl"], Description = "Old" };
            var latest = new ControlledSplitter { Games = ["game"], URLs = ["https://example.invalid/new.asl"], Description = "New" };
            if (active) old.Component = new RecordingComponent();
            try
            {
                factory.AutoSplitters = new Dictionary<string, AutoSplitter> { ["game"] = old };
                var run = new Run(new StandardComparisonGeneratorsFactory()) { GameName = "Game", AutoSplitter = old };
                run.AddSegment("Finish");
                var state = new LiveSplitState(run, null, null, null, new Settings { ActiveAutoSplitters = ["Game"] });
                using var editor = new RunEditorDialog(state);
                state.Form = editor;
                _ = editor.Handle;
                Application.DoEvents();
                Assert.Equal(active ? 0 : 1, old.Preparations);

                factory.AutoSplitters = new Dictionary<string, AutoSplitter> { ["game"] = latest };
                Application.DoEvents();
                Assert.Same(active ? old : latest, run.AutoSplitter);
                Assert.Equal(active ? "Old" : "New", Field<Label>(editor, "lblDescription").Text);
                Assert.Equal(active ? 0 : 1, latest.Preparations);
                old.Release.SetResult(true);
                latest.Release.SetResult(true);
                Application.DoEvents();
                Assert.Equal(active, old.IsActivated);
            }
            finally
            {
                old.Deactivate();
                typeof(AutoSplitterFactory).GetProperty(nameof(AutoSplitterFactory.Instance)).SetValue(null, original);
            }
        });
    }

    [Theory]
    [InlineData("unchanged")]
    [InlineData("game changed")]
    [InlineData("run replaced")]
    [InlineData("disabled")]
    [InlineData("deactivated")]
    [InlineData("started")]
    [InlineData("closed")]
    [InlineData("download failed with cache")]
    [InlineData("download failed without cache")]
    [InlineData("missing dependency")]
    public void RecheckCurrentRunAfterDownloading(string change)
    {
        OnStaThread(() =>
        {
            string originalPath = ComponentManager.BasePath;
            var originalFactories = ComponentManager.ComponentFactories;
            string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
            Directory.CreateDirectory(Path.Combine(directory, "Components"));
            using var form = new Form();
            _ = form.Handle;
            try
            {
                ComponentManager.BasePath = directory;
                var componentFactory = new ScriptFactory();
                typeof(ComponentManager).GetProperty(nameof(ComponentManager.ComponentFactories)).SetValue(null,
                    new Dictionary<string, IComponentFactory> { ["LiveSplit.ScriptableAutoSplit.dll"] = componentFactory });
                var splitter = new ControlledSplitter { Type = AutoSplitterType.Script, Games = ["test game"], URLs = ["https://example.invalid/test.asl"] };
                if (change == "missing dependency")
                {
                    splitter.URLs.Add("https://example.invalid/helper.dat");
                }
                if (change == "download failed with cache")
                {
                    File.WriteAllText(splitter.LocalPath, "cached script");
                }
                var run = new Run(new StandardComparisonGeneratorsFactory()) { GameName = "Test Game", AutoSplitter = splitter };
                var settings = new XmlDocument();
                settings.LoadXml("<Settings gameName='Test Game'><Value>42</Value></Settings>");
                run.AutoSplitterSettings = settings.DocumentElement;
                var state = new LiveSplitState(run, form, null, null, new Settings { ActiveAutoSplitters = ["Test Game"] });

                Task activation = splitter.ActivateAsync(state);
                Assert.False(activation.IsCompleted, "Activation must yield while the network is pending.");
                Task secondActivation = splitter.ActivateAsync(state);
                Assert.Equal(1, splitter.Preparations);
                switch (change)
                {
                    case "game changed": run.GameName = "Other Game"; break;
                    case "run replaced": state.Run = new Run(new StandardComparisonGeneratorsFactory()) { GameName = "Test Game", AutoSplitter = splitter }; break;
                    case "disabled": state.Settings.ActiveAutoSplitters.Clear(); break;
                    case "deactivated": splitter.Deactivate(); break;
                    case "started": state.CurrentPhase = TimerPhase.Running; break;
                    case "closed": form.Dispose(); break;
                }
                if (!change.StartsWith("download failed"))
                {
                    File.WriteAllText(splitter.LocalPath, "test script");
                }
                splitter.Release.SetResult(true);
                PumpUntil(() => activation.IsCompleted && secondActivation.IsCompleted);
                activation.GetAwaiter().GetResult();
                secondActivation.GetAwaiter().GetResult();

                bool missing = change == "download failed without cache";
                Assert.Equal(!missing, File.Exists(splitter.LocalPath));
                if (!missing)
                {
                    Assert.Equal(change == "download failed with cache" ? "cached script" : "test script", File.ReadAllText(splitter.LocalPath));
                }
                Assert.Empty(Directory.GetFiles(Path.Combine(directory, "Components"), "*.tmp"));
                Assert.Equal(change == "unchanged" || change == "download failed with cache", splitter.IsActivated);
                if (change == "unchanged")
                {
                    Assert.Same(run.AutoSplitterSettings, componentFactory.Created.Settings);
                    Assert.Equal(Thread.CurrentThread.ManagedThreadId, componentFactory.CreationThread);
                    splitter.ActivateAsync(state).GetAwaiter().GetResult();
                    Assert.Equal(1, componentFactory.CreationCount);
                    splitter.Deactivate();
                    splitter.ActivateAsync(state).GetAwaiter().GetResult();
                    Assert.Equal(2, splitter.Preparations);
                }
                else if (change == "started" || change == "deactivated")
                {
                    state.CurrentPhase = TimerPhase.NotRunning;
                    splitter.ActivateAsync(state).GetAwaiter().GetResult();
                    Assert.True(splitter.IsActivated);
                    Assert.Equal(1, splitter.Preparations);
                }
                else if (change is "download failed without cache" or "download failed with cache" or "missing dependency")
                {
                    splitter.Deactivate();
                    File.WriteAllText(splitter.LocalPath, "updated script");
                    File.WriteAllText(Path.Combine(directory, "Components", "helper.dat"), "dependency");
                    splitter.ActivateAsync(state).GetAwaiter().GetResult();
                    Assert.Equal(2, splitter.Preparations);
                    Assert.True(splitter.IsActivated);
                }
                splitter.Deactivate();
            }
            finally
            {
                ComponentManager.BasePath = originalPath;
                typeof(ComponentManager).GetProperty(nameof(ComponentManager.ComponentFactories)).SetValue(null, originalFactories);
                Directory.Delete(directory, true);
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SelectTheEditedGameBeforeStartingItsDownload(bool gameExists)
    {
        OnStaThread(() =>
        {
            AutoSplitterFactory original = AutoSplitterFactory.Instance;
            var factory = (AutoSplitterFactory)Activator.CreateInstance(typeof(AutoSplitterFactory), true);
            typeof(AutoSplitterFactory).GetProperty(nameof(AutoSplitterFactory.Instance)).SetValue(null, factory);
            var previous = new AutoSplitter { Games = ["old game"], URLs = ["https://example.invalid/old.asl"], Description = "Old", Component = new RecordingComponent() };
            var next = new ControlledSplitter { Type = AutoSplitterType.Script, Games = ["new game"], URLs = ["https://example.invalid/new.asl"], Description = "New" };
            factory.AutoSplitters = new Dictionary<string, AutoSplitter> { ["old game"] = previous };
            if (gameExists) factory.AutoSplitters.Add("new game", next);
            var run = new Run(new StandardComparisonGeneratorsFactory()) { GameName = "Old Game", AutoSplitter = previous };
            run.AddSegment("Finish");
            var state = new LiveSplitState(run, null, null, null, new Settings { ActiveAutoSplitters = ["New Game"] });
            try
            {
                using var editor = new RunEditorDialog(state);
                state.Form = editor;
                _ = editor.Handle;
                Application.DoEvents();
                var combo = Field<ComboBox>(editor, "cbxGameName");
                _ = combo.Handle;
                combo.Text = "Old Game";
                Assert.True(Field<Button>(editor, "btnSettings").Enabled);
                typeof(RunEditorDialog).GetField("IsInitialized", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(editor, true);
                combo.Text = gameExists ? "New Game" : "Missing Game";

                Assert.Equal("Old Game", run.GameName);
                Assert.Equal(gameExists, run.AutoSplitter != null);
                Assert.False(Field<Button>(editor, "btnSettings").Enabled);
                Assert.Equal(0, next.Preparations);
                if (gameExists)
                {
                    typeof(RunEditorDialog).GetMethod("cbxGameName_Validated", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(editor, [combo, EventArgs.Empty]);
                    Assert.Equal(1, next.Preparations);
                    Assert.Equal("New Game", run.GameName);
                    next.Release.SetResult(true);
                    PumpUntil(() => Field<Task>(editor, "_autoSplitterActivation").IsCompleted);
                }
            }
            finally
            {
                typeof(AutoSplitterFactory).GetProperty(nameof(AutoSplitterFactory.Instance)).SetValue(null, original);
            }
        });
    }

    // Keep focus and validation behavior while skipping unrelated online game-name suggestions.
    private sealed class TestEditor(LiveSplitState state) : RunEditorDialog(state)
    {
        protected override void OnLoad(EventArgs e) => IsInitialized = true;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClickingActivateAfterEditingGameKeepsThatGameEnabled(bool moveFocusBeforeClick)
    {
        OnStaThread(() =>
        {
            AutoSplitterFactory original = AutoSplitterFactory.Instance;
            var originalFactories = ComponentManager.ComponentFactories;
            string directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())).FullName;
            string originalPath = ComponentManager.BasePath;
            try
            {
                ComponentManager.BasePath = directory;
                Directory.CreateDirectory(Path.Combine(directory, "Components"));
                var scriptFactory = new ScriptFactory();
                typeof(ComponentManager).GetProperty(nameof(ComponentManager.ComponentFactories)).SetValue(null,
                    new Dictionary<string, IComponentFactory> { ["LiveSplit.ScriptableAutoSplit.dll"] = scriptFactory });
                var next = new ControlledSplitter { Type = AutoSplitterType.Script, Games = ["new game"], URLs = ["https://example.invalid/test.asl"] };
                File.WriteAllText(next.LocalPath, "cached script");
                var catalog = new ListFactory { AutoSplitters = new Dictionary<string, AutoSplitter> { ["new game"] = next } };
                typeof(AutoSplitterFactory).GetProperty(nameof(AutoSplitterFactory.Instance)).SetValue(null, catalog);
                var run = new Run(new StandardComparisonGeneratorsFactory()) { GameName = "Old Game" };
                run.AddSegment("Finish");
                var state = new LiveSplitState(run, null, null, null, new Settings { ActiveAutoSplitters = ["New Game"] });
                using var editor = new TestEditor(state);
                state.Form = editor;
                editor.Show();
                var combo = Field<ComboBox>(editor, "cbxGameName");
                var button = Field<Button>(editor, "btnActivate");
                editor.Activate();
                Application.DoEvents();
                Assert.True(combo.Focus());
                combo.Text = "New Game";
                Assert.Equal("Old Game", run.GameName);
                Assert.Equal(0, next.Preparations);
                editor.BeginInvoke(new Action(() => next.Release.TrySetResult(true)));
                if (moveFocusBeforeClick)
                {
                    // A mouse click moves focus to the button before the Click event.
                    Assert.True(button.Focus());
                }
                button.PerformClick();
                Application.DoEvents();

                Assert.Equal("New Game", run.GameName);
                Assert.Contains("New Game", state.Settings.ActiveAutoSplitters);
                Assert.True(next.IsActivated);
                Assert.Equal(1, scriptFactory.CreationCount);
                button.PerformClick();
                Assert.DoesNotContain("New Game", state.Settings.ActiveAutoSplitters);
                Assert.False(next.IsActivated);
            }
            finally
            {
                typeof(AutoSplitterFactory).GetProperty(nameof(AutoSplitterFactory.Instance)).SetValue(null, original);
                typeof(ComponentManager).GetProperty(nameof(ComponentManager.ComponentFactories)).SetValue(null, originalFactories);
                ComponentManager.BasePath = originalPath;
                Directory.Delete(directory, true);
            }
        });
    }

    [Fact]
    public void SwitchingGamesDiscardsLateWritesToTheSameFile()
    {
        OnStaThread(() =>
        {
            AutoSplitterFactory original = AutoSplitterFactory.Instance;
            string originalPath = ComponentManager.BasePath;
            IWebProxy originalProxy = WebRequest.DefaultWebProxy;
            string directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())).FullName;
            try
            {
                ComponentManager.BasePath = directory;
                Directory.CreateDirectory(Path.Combine(directory, "Components"));
                WebRequest.DefaultWebProxy = null;
                using var slow = new LocalServer(200, holdResponse: true, body: "old game");
                using var fast = new LocalServer(200, body: "new game");
                var old = new AutoSplitter { URLs = [slow.Url] };
                var next = new AutoSplitter { URLs = [fast.Url] };
                var catalog = new ListFactory { AutoSplitters = new Dictionary<string, AutoSplitter> { ["old game"] = old, ["new game"] = next } };
                typeof(AutoSplitterFactory).GetProperty(nameof(AutoSplitterFactory.Instance)).SetValue(null, catalog);
                var run = new Run(new StandardComparisonGeneratorsFactory()) { GameName = "Old Game", AutoSplitter = old };
                run.AddSegment("Finish");
                var state = new LiveSplitState(run, null, null, null, new Settings());
                using var editor = new TestEditor(state);
                state.Form = editor;
                editor.Show();
                Task<bool> oldDownload = old.ForceUpdateAsync(null);
                Assert.Same(slow.Requested.Task, Task.WhenAny(slow.Requested.Task, oldDownload).GetAwaiter().GetResult());
                Field<ComboBox>(editor, "cbxGameName").Text = "New Game";
                Assert.Same(next, run.AutoSplitter);
                Assert.Equal(old.LocalPath, next.LocalPath);
                Assert.True(next.ForceUpdateAsync(null).GetAwaiter().GetResult());
                slow.Release.SetResult(true);
                bool published = oldDownload.GetAwaiter().GetResult();
                Assert.Equal("new game", File.ReadAllText(next.LocalPath));
                Assert.False(published);
                Assert.Empty(Directory.GetFiles(Path.Combine(directory, "Components"), "*.tmp"));
            }
            finally
            {
                typeof(AutoSplitterFactory).GetProperty(nameof(AutoSplitterFactory.Instance)).SetValue(null, original);
                ComponentManager.BasePath = originalPath;
                WebRequest.DefaultWebProxy = originalProxy;
                Directory.Delete(directory, true);
            }
        });
    }

    [Theory]
    [InlineData(200, false, "test script")]
    [InlineData(503, false, "cached script")]
    [InlineData(200, true, "cached script")]
    public async Task PreserveCachedFilesWhenAnUpdateFails(int status, bool holdResponse, string expected)
    {
        string originalPath = ComponentManager.BasePath;
        IWebProxy originalProxy = WebRequest.DefaultWebProxy;
        string directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(Path.Combine(directory, "Components"));
        try
        {
            ComponentManager.BasePath = directory;
            WebRequest.DefaultWebProxy = null;
            using var server = new LocalServer(status, holdResponse);
            var splitter = new AutoSplitter { URLs = [server.Url] };
            File.WriteAllText(splitter.LocalPath, "cached script");
            bool succeeded = await splitter.ForceUpdateAsync(null);
            Assert.True(server.Requested.Task.IsCompleted);
            Assert.Equal(status == 200 && !holdResponse, succeeded);
            Assert.Equal(expected, File.ReadAllText(splitter.LocalPath));
            Assert.Empty(Directory.GetFiles(Path.Combine(directory, "Components"), "*.tmp"));
        }
        finally
        {
            WebRequest.DefaultWebProxy = originalProxy;
            ComponentManager.BasePath = originalPath;
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task SupersededDownloadCannotOverwriteTheNewDefinitionsFile()
    {
        string originalPath = ComponentManager.BasePath;
        IWebProxy originalProxy = WebRequest.DefaultWebProxy;
        string directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())).FullName;
        try
        {
            ComponentManager.BasePath = directory;
            WebRequest.DefaultWebProxy = null;
            Directory.CreateDirectory(Path.Combine(directory, "Components"));
            using var server = new LocalServer(200, holdResponse: true);
            var old = new AutoSplitter { URLs = [server.Url] };
            var run = new Run(new StandardComparisonGeneratorsFactory()) { GameName = "game", AutoSplitter = old };
            Task<bool> download = old.ForceUpdateAsync(null);
            Assert.Same(server.Requested.Task, await Task.WhenAny(server.Requested.Task, download));

            var latest = new AutoSplitter { URLs = ["https://example.invalid/test.asl"] };
            var factory = new ListFactory { AutoSplitters = new Dictionary<string, AutoSplitter> { ["game"] = latest } };
            Assert.Same(latest, factory.Reconcile(run, run.GameName));
            File.WriteAllText(latest.LocalPath, "new definition");
            server.Release.SetResult(true);
            Assert.False(await download);
            Assert.Equal("new definition", File.ReadAllText(latest.LocalPath));
            Assert.Empty(Directory.GetFiles(Path.Combine(directory, "Components"), "*.tmp"));
        }
        finally
        {
            WebRequest.DefaultWebProxy = originalProxy;
            ComponentManager.BasePath = originalPath;
            Directory.Delete(directory, true);
        }
    }

    private static T Field<T>(RunEditorDialog editor, string name) =>
        (T)typeof(RunEditorDialog).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(editor);

    public class ScriptFactory : IComponentFactory
    {
        public string ComponentName => "Test";
        public string Description => "Test";
        public ComponentCategory Category => ComponentCategory.Other;
        public string UpdateName => "Test";
        public string XMLURL => "";
        public string UpdateURL => "";
        public Version Version => new(1, 0);
        public int CreationThread;
        public int CreationCount;
        public RecordingComponent Created;
        public IComponent Create(LiveSplitState state) => Create(state, "");
        public IComponent Create(LiveSplitState state, string path)
        {
            CreationThread = Thread.CurrentThread.ManagedThreadId;
            CreationCount++;
            return Created = new RecordingComponent();
        }
    }

    public class RecordingComponent : SeparatorComponent, IComponent
    {
        private readonly Control settingsControl = new();
        public XmlNode Settings;
        public new void SetSettings(XmlNode settings) => Settings = settings;
        public new Control GetSettingsControl(LayoutMode mode) => settingsControl;
        public new void Dispose() => settingsControl.Dispose();
    }

    private sealed class ControlledSplitter : AutoSplitter
    {
        public int Preparations { get; private set; }
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override Task PrepareFilesAsync(IProgress<AutoSplitterUpdateProgress> progress)
        {
            Preparations++;
            return Release.Task;
        }
    }

    private sealed class LocalServer : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly int status;
        private readonly string body;
        public string Url { get; }

        public TaskCompletionSource<bool> Requested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public LocalServer(int status, bool holdResponse = false, string body = "test script")
        {
            this.status = status;
            this.body = body;
            if (!holdResponse) Release.SetResult(true);
            listener.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/test.asl";
            _ = Task.Run(RespondAsync);
        }

        private async Task RespondAsync()
        {
            try
            {
                using TcpClient client = await listener.AcceptTcpClientAsync();
                using NetworkStream stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true);
                while (!string.IsNullOrEmpty(await reader.ReadLineAsync())) { }
                Requested.SetResult(true);
                await Release.Task;
                byte[] response = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} Test\r\nContent-Length: {Encoding.ASCII.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}");
                await stream.WriteAsync(response, 0, response.Length);
            }
            catch (ObjectDisposedException) { }
            catch (SocketException) { }
            catch (IOException) { }
        }

        public void Dispose()
        {
            Release.TrySetResult(true);
            listener.Stop();
        }
    }

    private static void PumpUntil(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(8);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            Application.DoEvents();
            Thread.Sleep(1);
        }
        Assert.True(condition(), "The UI did not observe the background update.");
    }

    private static void OnStaThread(Action action)
    {
        Exception failure = null;
        var thread = new Thread(() =>
        {
            void RunTest(object sender, EventArgs e)
            {
                Application.Idle -= RunTest;
                try { action(); }
                catch (Exception ex) { failure = ex; }
                finally { Application.ExitThread(); }
            }
            Application.Idle += RunTest;
            Application.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(15)), "UI test timed out.");
        if (failure != null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }
}
