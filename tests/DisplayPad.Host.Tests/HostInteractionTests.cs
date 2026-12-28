using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Markup;
using System.Windows.Threading;
using System.Xml.Linq;
using DisplayPad.Host.Services;
using DisplayPad.Host.ViewModels;
using DisplayPad.Shared.Models;
using Xunit;

namespace DisplayPad.Host.Tests;

public sealed class HostInteractionTests
{
    [Fact]
    public void LearningConsumesTheTwelfthPressAndTheNextPressUsesTheNewMap() => OnDispatcher(async () =>
    {
        var device = new TestDevice();
        var repo = new TestRepository();
        var config = CreateConfig();
        var keys = config.Profiles[0].Pages[0].Keys;
        keys[0].Action.Type = KeyActionType.SwitchPage;
        keys[11].Action.Type = KeyActionType.SwitchPage;
        keys[11].Action.PageSwitchMode = PageSwitchMode.GoTo;
        keys[11].Action.TargetPage = 1;
        using var vm = new MainViewModel(config, device, repo);
        await vm.ToggleLearnModeCommand.ExecuteAsync(null);
        Assert.True(vm.LearnModeActive);
        device.Press(11);
        device.Press(11); // duplicate must not complete the sequence early
        for (int matrix = 10; matrix > 0; matrix--) device.Press(matrix);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.True(vm.LearnModeActive);
        device.Press(0);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.False(vm.LearnModeActive);
        Assert.Same(vm.Pages[0], vm.ActivePage);
        Assert.Equal(Enumerable.Range(0, 12).Reverse(), repo.Saved!.KeyMatrixMap);
        device.Press(0);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Same(vm.Pages[0], vm.ActivePage);
        await WaitForTransfer(vm);
        device.Press(11);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Same(vm.Pages[1], vm.ActivePage);
        await WaitForTransfer(vm);
    });

    [Fact]
    public void RealKeyEventAfterSwapUsesTheLastUploadedAction() => OnDispatcher(async () =>
    {
        var device = new TestDevice();
        var config = CreateConfig();
        config.Profiles[0].Pages[0].Keys[0].Action.Type = KeyActionType.SwitchPage;
        using var vm = new MainViewModel(config, device, new TestRepository());
        await vm.UploadToDeviceCommand.ExecuteAsync(null);
        var page = vm.EditorPage;
        Assert.True(page.MoveKey(page.Keys[0], page.Keys[1], false));
        device.Press(0);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Same(vm.Pages[1], vm.ActivePage);
        await WaitForTransfer(vm);
    });

    [Fact]
    public void PadFollowsMovedFolderAndRequiresUploadForReplacedFolder() => OnDispatcher(async () =>
    {
        var device = new TestDevice();
        using var vm = new MainViewModel(CreateConfig(), device, new TestRepository());
        var root = vm.EditorPage;
        var key = root.Keys[0];
        key.EditorAction = EditorActionType.Folder;
        var folder = key.FolderPage!;
        root.Keys[1].EditorAction = EditorActionType.SwitchPage;
        await vm.UploadToDeviceCommand.ExecuteAsync(null);

        Assert.True(root.MoveKey(key, root.Keys[1], false));
        device.Press(0);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        await WaitForTransfer(vm);
        Assert.Same(folder, vm.EditorPage);

        device.Press(AppConfig.FolderBackKeyIndex); // transfers the reordered root
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        await WaitForTransfer(vm);
        Assert.Same(root, vm.EditorPage);
        key.EditorAction = EditorActionType.SwitchPage;
        device.Press(1);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Same(root, vm.EditorPage);
        Assert.Contains("MsgDeviceNeedsUpload", vm.StatusMessage);
    });

    [Fact]
    public void ActualFolderPickerIsDisabledAtMaximumDepth() => OnDispatcher(async () =>
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "DisplayPadRemote.sln"))) root = root.Parent;
        var xaml = XDocument.Load(Path.Combine(root!.FullName, "src", "DisplayPad.Host", "MainWindow.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var markup = new XElement(xaml.Descendants().Single(n => (string?)n.Attribute(x + "Name") == "ActionTypePicker"));
        markup.SetAttributeValue(XNamespace.Xmlns + "x", x.NamespaceName);
        markup.SetAttributeValue(XNamespace.Xmlns + "vm", "clr-namespace:DisplayPad.Host.ViewModels;assembly=DisplayPad.Host");
        var picker = (ComboBox)XamlReader.Parse(markup.ToString());
        var item = picker.Items.Cast<ComboBoxItem>().Single(i => (EditorActionType)i.Tag == EditorActionType.Folder);
        var parent = new KeyViewModel(new KeyConfig(), ConfigValidator.MaximumFolderDepth - 1);
        picker.DataContext = parent;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.True(item.IsEnabled);
        picker.SelectedItem = item;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.NotNull(parent.FolderPage);
        picker.DataContext = parent.FolderPage.Keys[0];
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.False(item.IsEnabled);
    });

    [Theory]
    [InlineData(ObsCommand.SetScene)]
    [InlineData(ObsCommand.ToggleMute)]
    public void ObsRefreshPreservesSelectionAndFreeText(ObsCommand command) => OnDispatcher(async () =>
    {
        using var vm = new MainViewModel(CreateConfig(), new TestDevice(), new TestRepository());
        var key = vm.SelectedKey;
        key.ActionType = KeyActionType.Obs;
        key.ObsCommand = command;
        vm.UpdateObsChoices(["A", "B"], ["Desktop", "Mic"]);
        var box = new ComboBox
        {
            DataContext = key, IsEditable = true,
            ItemsSource = command == ObsCommand.SetScene ? vm.ObsSceneNames : vm.ObsInputNames
        };
        box.SetBinding(ComboBox.TextProperty, new Binding(nameof(KeyViewModel.ObsParameter))
            { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });
        box.ApplyTemplate();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        box.SelectedIndex = 1;
        var selected = command == ObsCommand.SetScene ? "B" : "Mic";
        Assert.Equal(selected, key.ObsParameter);
        vm.UpdateObsChoices(["B", "A", "C"], ["Game", "Desktop", "Mic"]);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Equal(selected, box.SelectedItem);
        Assert.Equal(selected, key.ToModel().Action.ObsParameter);
        vm.UpdateObsChoices([], []);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Equal(selected, box.Text);
        Assert.Equal(selected, key.ObsParameter);
        key.ObsParameter = "Free text";
        vm.UpdateObsChoices(["A"], ["Desktop"]);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Equal("Free text", key.ToModel().Action.ObsParameter);
    });

    [Fact]
    public void AppearanceSavesUseTheActiveProfilesLastSavedPosition() => OnDispatcher(() =>
    {
        var config = CreateConfig();
        config.Profiles.Add(new ProfileConfig { Name = "Q" });
        config.EnsureProfiles();
        var repo = new TestRepository();
        using var vm = new MainViewModel(config, new TestDevice(), repo);
        var first = vm.ActiveProfile!;
        first.Name = "Edited";
        Assert.True(vm.MoveProfile(first, 2));
        Assert.True(vm.TrySaveAppearance("de", "light"));
        Assert.Equal(new[] { "P", "Q" }, repo.Saved!.Profiles.Select(p => p.Name));
        Assert.Equal(0, repo.Saved.ActiveProfileIndex);
        vm.ActiveProfile = vm.Profiles[0];
        Assert.True(vm.TrySaveAppearance("en", "light"));
        Assert.Equal("Q", repo.Saved.Profiles[repo.Saved.ActiveProfileIndex].Name);
        Assert.True(vm.TrySave().Success);
        Assert.Equal(new[] { "Q", "Edited" }, repo.Saved.Profiles.Select(p => p.Name));
        Assert.True(vm.MoveProfile(first, 0));
        Assert.True(vm.TrySaveAppearance("de", "dark"));
        Assert.Equal("Q", repo.Saved.Profiles[repo.Saved.ActiveProfileIndex].Name);
        return Task.CompletedTask;
    });

    [Fact]
    public void FailedSaveStopsUploadAndPreservesConnectionSettings() => OnDispatcher(async () =>
    {
        var repo = new TestRepository { RejectWrites = true };
        var device = new TestDevice();
        using var vm = new MainViewModel(CreateConfig(), device, repo);
        var result = vm.TrySave(config =>
        {
            config.AgentHost = "new-host";
            config.AgentToken = "test";
            config.ObsPassword = "new-password";
            config.ObsPort = 9999;
        });
        Assert.Equal(OperationErrorCode.ConfigPortInvalid, result.ErrorCode);
        Assert.Equal("127.0.0.1", vm.AgentHost);
        Assert.Empty(vm.AgentToken);
        Assert.Empty(vm.ObsPassword);
        Assert.Equal(4455, vm.ObsPort);
        await vm.UploadToDeviceCommand.ExecuteAsync(null);
        Assert.Contains("ErrorConfigPortInvalid", vm.StatusMessage);
        Assert.Equal(0, device.UploadCount);
        Assert.Null(repo.Saved);
        repo.RejectWrites = false;
        await vm.UploadToDeviceCommand.ExecuteAsync(null);
        Assert.Equal(12, device.UploadCount);
        Assert.NotNull(repo.Saved);
    });

    [Fact]
    public void FailedLearningSaveDoesNotClaimSuccessOrReplaceActiveMap() => OnDispatcher(async () =>
    {
        var repo = new TestRepository { RejectWrites = true };
        var device = new TestDevice();
        var config = CreateConfig();
        config.Profiles[0].Pages[0].Keys[0].Action.Type = KeyActionType.SwitchPage;
        using var vm = new MainViewModel(config, device, repo);
        await vm.ToggleLearnModeCommand.ExecuteAsync(null);
        for (int matrix = 11; matrix >= 0; matrix--) device.Press(matrix);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.False(vm.LearnModeActive);
        Assert.Contains("ErrorConfigPortInvalid", vm.StatusMessage);
        Assert.Null(repo.Saved);
        device.Press(0);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Same(vm.Pages[1], vm.ActivePage);
        await WaitForTransfer(vm);
    });

    [Theory]
    [InlineData(true, "MsgResetOk")]
    [InlineData(false, "MsgResetFail")]
    [InlineData(null, "ErrorWithTechnicalDetail")]
    public void ResetBlocksPadAndDiscardsOldPicturesUntilFreshUpload(bool? result, string expectedStatus) => OnDispatcher(async () =>
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var device = new TestDevice
        {
            Reset = () =>
            {
                started.SetResult();
                if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                return result ?? throw new IOException("SDK error");
            }
        };
        using var vm = new MainViewModel(CreateConfig(), device, new TestRepository());
        var root = vm.EditorPage;
        root.Keys[0].ActionType = KeyActionType.SwitchPage;
        await vm.UploadToDeviceCommand.ExecuteAsync(null);
        var reset = vm.RequestMappingResetAsync(() => true);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(vm.CanNavigate);
            Assert.Contains("MsgResetting", vm.StatusMessage);
            device.Press(0);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            Assert.Same(root, vm.ActivePage);
            Assert.Equal(12, device.UploadCount);
        }
        finally { release.Set(); }
        await reset;

        Assert.True(vm.CanNavigate);
        Assert.Contains(expectedStatus, vm.StatusMessage);
        Assert.Contains("MsgDeviceNeedsUpload", vm.DeviceStatusText);
        device.Press(0);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Same(root, vm.ActivePage);

        device.FailOnUpload = 15;
        await vm.UploadToDeviceCommand.ExecuteAsync(null);
        Assert.Equal(15, device.UploadCount); // No rollback to the old twelve pictures.
        Assert.Contains("MsgDeviceNeedsUpload", vm.DeviceStatusText);
        device.Press(0);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Same(root, vm.ActivePage);

        await vm.UploadToDeviceCommand.ExecuteAsync(null);
        Assert.Equal(27, device.UploadCount);
        device.Press(0);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Same(vm.Pages[1], vm.ActivePage);
        await WaitForTransfer(vm);
    });

    [Fact]
    public void CancelledResetLeavesUploadedBindingActive() => OnDispatcher(async () =>
    {
        var device = new TestDevice();
        using var vm = new MainViewModel(CreateConfig(), device, new TestRepository());
        vm.SelectedKey.ActionType = KeyActionType.SwitchPage;
        await vm.UploadToDeviceCommand.ExecuteAsync(null);
        await vm.RequestMappingResetAsync(() => false);
        Assert.Equal(0, device.ResetCount);
        Assert.Equal(12, device.UploadCount);
        device.Press(0);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Same(vm.Pages[1], vm.ActivePage);
        await WaitForTransfer(vm);
    });

    [Fact]
    public void ResetRechecksNavigationAfterConfirmationDialog() => OnDispatcher(async () =>
    {
        var device = new TestDevice();
        using var vm = new MainViewModel(CreateConfig(), device, new TestRepository());
        await vm.UploadToDeviceCommand.ExecuteAsync(null);
        await vm.RequestMappingResetAsync(() =>
        {
            vm.ActivePage = vm.Pages[1];
            Assert.False(vm.CanNavigate);
            return true;
        });
        await WaitForTransfer(vm);
        Assert.Equal(0, device.ResetCount);
        Assert.Equal(24, device.UploadCount);
        Assert.Contains("MsgDeviceConnected", vm.DeviceStatusText);
    });

    public static IEnumerable<object[]> DistinctPageCases() =>
        from source in Enumerable.Range(0, 4)
        from target in Enumerable.Range(0, 4)
        from deleted in Enumerable.Range(0, 4)
        where source != target && source != deleted && target != deleted
        select new object[] { source, target, deleted };

    [Theory]
    [MemberData(nameof(DistinctPageCases))]
    public void DeletePageKeepsSurvivingDestinationAfterSaveAndAppend(int source, int target, int deleted) => OnDispatcher(async () =>
    {
        var repo = new TestRepository();
        using var vm = new MainViewModel(CreateConfig("ABCD"), new TestDevice(), repo);
        var from = vm.Pages[source];
        var destination = vm.Pages[target];
        SetJump(from.Keys[0], target + 1);
        vm.ActivePage = vm.Pages[deleted];
        await vm.RemovePageCommand.ExecuteAsync(null);
        Assert.Equal(3, vm.Pages.Count);
        Assert.Equal(vm.Pages.IndexOf(destination) + 1, from.Keys[0].TargetPage);
        vm.ActivePage = from;
        await vm.TestActionCommand.ExecuteAsync(null);
        Assert.Same(destination, vm.ActivePage);
        Assert.True(vm.TrySave().Success);

        var saved = JsonSerializer.Deserialize<AppConfig>(JsonSerializer.Serialize(repo.Saved))!;
        ConfigValidator.Validate(saved);
        using var restored = new MainViewModel(saved, new TestDevice(), new TestRepository());
        restored.AddPageCommand.Execute(null);
        restored.ActivePage = restored.Pages.Single(p => p.Name == from.Name);
        await restored.TestActionCommand.ExecuteAsync(null);
        Assert.Equal(destination.Name, restored.ActivePage!.Name);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeletePageUpdatesFirstUploadAndNestedFolderJumps(bool moveBeforeDeleting) => OnDispatcher(async () =>
    {
        var device = new TestDevice();
        using var vm = new MainViewModel(CreateConfig("ABCD"), device, new TestRepository());
        var root = vm.Pages[0];
        var removed = vm.Pages[1];
        var destination = vm.Pages[2];
        SetJump(root.Keys[0], 3);
        root.Keys[1].ActionType = KeyActionType.Folder;
        SetJump(root.Keys[1].FolderPage!.Keys[0], 3);
        var list = new ListBox { DataContext = vm, ItemsSource = vm.Pages };
        list.SetBinding(ListBox.SelectedItemProperty, new Binding(nameof(vm.ActivePage)) { Mode = BindingMode.TwoWay });
        if (moveBeforeDeleting) Assert.True(vm.MovePage(removed, 4));
        list.SelectedItem = removed;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Same(removed, vm.ActivePage);
        await vm.UploadToDeviceCommand.ExecuteAsync(null);
        await vm.RemovePageCommand.ExecuteAsync(null);
        Assert.Same(vm.ActivePage, list.SelectedItem);
        Assert.Equal(new[] { "A", "C", "D" }, vm.Pages.Select(p => p.Name));
        if (moveBeforeDeleting)
        {
            vm.ActivePage = root;
            await WaitForTransfer(vm);
        }
        Assert.Same(root, vm.EditorPage);
        device.Press(0);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Same(destination, vm.ActivePage);
        await WaitForTransfer(vm);
        vm.ActivePage = root;
        await WaitForTransfer(vm);
        device.Press(1);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        await WaitForTransfer(vm);
        Assert.True(vm.InFolderEditor);
        device.Press(0);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Same(destination, vm.ActivePage);
        await WaitForTransfer(vm);
    });

    [Fact]
    public void DeletedDestinationDisablesOnlyDirectJumpsAndReportsThemAfterUpload() => OnDispatcher(async () =>
    {
        var repo = new TestRepository();
        var device = new TestDevice();
        using var vm = new MainViewModel(CreateConfig("ABC"), device, repo);
        var remaining = vm.Pages[1];
        var keys = remaining.Keys;
        SetJump(keys[0], 1);
        keys[0].Label = "A";
        keys[1].ActionType = KeyActionType.Folder;
        var sub = keys[1].FolderPage!.Keys[2];
        sub.ActionType = KeyActionType.Folder;
        var nested = sub.FolderPage!.Keys[0];
        SetJump(nested, 1);
        SetJump(vm.Pages[2].Keys[0], 1);
        keys[2].ActionType = KeyActionType.SwitchPage;
        keys[2].PageSwitchMode = PageSwitchMode.Previous;
        keys[3].ActionType = KeyActionType.SwitchPage;
        keys[3].PageSwitchMode = PageSwitchMode.Next;
        await vm.UploadToDeviceCommand.ExecuteAsync(null);
        await vm.RemovePageCommand.ExecuteAsync(null);
        Assert.Same(remaining, vm.ActivePage);
        Assert.Equal("1/2", vm.PageIndicator);
        Assert.Equal(KeyActionType.None, keys[0].ActionType);
        Assert.Equal("A", keys[0].Label);
        Assert.Equal(KeyActionType.None, nested.ActionType);
        Assert.Equal(KeyActionType.None, vm.Pages[1].Keys[0].ActionType);
        Assert.Equal(PageSwitchMode.Previous, keys[2].ToModel().Action.PageSwitchMode);
        Assert.Equal(KeyActionType.SwitchPage, keys[3].ActionType);
        Assert.Contains("MsgPageJumpsDisabled", vm.StatusMessage);
        Assert.Contains("MsgUploadDone", vm.StatusMessage);
        device.Press(0);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Equal(24, device.UploadCount);
        Assert.True(vm.TrySave().Success);
        Assert.Equal(KeyActionType.None, repo.Saved!.Profiles[0].Pages[0].Keys[0].Action.Type);
    });

    [Fact]
    public void DeletingLastDestinationPreservesUploadErrorAndDoesNotRedirectToNewPage() => OnDispatcher(async () =>
    {
        var device = new TestDevice { FailOnUpload = 13 };
        using var vm = new MainViewModel(CreateConfig("AB"), device, new TestRepository());
        var source = vm.Pages[0];
        SetJump(source.Keys[0], 2);
        vm.ActivePage = vm.Pages[1];
        await vm.UploadToDeviceCommand.ExecuteAsync(null);
        await vm.RemovePageCommand.ExecuteAsync(null);
        Assert.Same(source, Assert.Single(vm.Pages));
        Assert.Contains("MsgPageJumpsDisabled", vm.StatusMessage);
        Assert.Contains("MsgUploadRolledBack", vm.StatusMessage);
        Assert.Contains("MsgDeviceNeedsUpload", vm.DeviceStatusText);
        await vm.RemovePageCommand.ExecuteAsync(null);
        Assert.Contains("MsgLastPage", vm.StatusMessage);

        vm.AddPageCommand.Execute(null);
        await WaitForTransfer(vm);
        vm.ActivePage = source;
        await WaitForTransfer(vm);
        device.Press(0);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Same(source, vm.ActivePage);
        Assert.Equal(KeyActionType.None, vm.SelectedKey.ActionType);
    });

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(3)]
    public void InvalidPageJumpReportsErrorWithoutRedirectingOrUploading(int number) => OnDispatcher(async () =>
    {
        var device = new TestDevice();
        using var vm = new MainViewModel(CreateConfig(), device, new TestRepository());
        var start = number < 1 ? vm.Pages[1] : vm.Pages[0];
        vm.ActivePage = start;
        SetJump(start.Keys[0], number);
        await vm.UploadToDeviceCommand.ExecuteAsync(null);
        device.Press(0);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.Same(start, vm.ActivePage);
        Assert.Contains("MsgInvalidPageTarget", vm.StatusMessage);
        await vm.TestActionCommand.ExecuteAsync(null);
        Assert.Same(start, vm.ActivePage);
        Assert.Contains("MsgInvalidPageTarget", vm.StatusMessage);
        Assert.Equal(12, device.UploadCount);
    });

    private static void SetJump(KeyViewModel key, int number)
    {
        key.ActionType = KeyActionType.SwitchPage;
        key.PageSwitchMode = PageSwitchMode.GoTo;
        key.TargetPage = number;
    }

    private static AppConfig CreateConfig(string pages = "AB")
    {
        var config = new AppConfig
        {
            Profiles = [new ProfileConfig { Name = "P", Pages = pages.Select(name => new PageConfig { Name = name.ToString() }).ToList() }]
        };
        config.EnsureProfiles();
        return config;
    }

    private static async Task WaitForTransfer(MainViewModel vm)
    {
        while (!vm.CanEdit) await Task.Delay(5);
    }

    private static void OnDispatcher(Func<Task> test)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.BeginInvoke(new Action(async () =>
            {
                try { await test(); }
                catch (Exception ex) { error = ex; }
                finally { dispatcher.InvokeShutdown(); }
            }));
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(20)), "WPF test timed out");
        if (error is not null) ExceptionDispatchInfo.Capture(error).Throw();
    }

    private sealed class TestRepository : IConfigRepository
    {
        public AppConfig? Saved { get; private set; }
        public bool RejectWrites { get; set; }
        public ConfigLoadResult Load() => throw new NotSupportedException();
        public void Save(AppConfig config)
        {
            if (RejectWrites)
                throw new ConfigValidationException(OperationResult.Fail(OperationErrorCode.ConfigPortInvalid));
            Saved = config;
        }
    }

    private sealed class TestDevice : IDeviceService
    {
        public event Action<int>? RawKeyPressed;
        public event Action<bool>? PlugChanged { add { } remove { } }
        public void Press(int matrix) => RawKeyPressed?.Invoke(matrix);
        public bool IsConnected => true;
        public bool TryFindDevice() => true;
        public int UploadCount { get; private set; }
        public int? FailOnUpload { get; set; }
        public int ResetCount { get; private set; }
        public Func<bool> Reset { get; init; } = () => true;
        public bool UploadKeyImage(int keyIndex, string imagePath, int indexBase)
        {
            UploadCount++;
            return UploadCount != FailOnUpload;
        }
        public bool TakeControl() => true;
        public bool ResetStoredMappings()
        {
            ResetCount++;
            return Reset();
        }
        public void Dispose() { }
    }
}
