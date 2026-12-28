using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using DisplayPad.Host.Services;
using DisplayPad.Shared.Models;

namespace DisplayPad.Host.ViewModels;

public partial class ProfileViewModel : ObservableObject
{
    [ObservableProperty]
    private string _name;

    public ObservableCollection<PageViewModel> Pages { get; } = new();

    public ProfileViewModel(ProfileConfig model)
    {
        _name = model.Name;
        foreach (var page in model.Pages)
            Pages.Add(new PageViewModel(page));
    }

    public bool MovePage(PageViewModel source, int insertionIndex, PageConfig? displayedPage = null)
    {
        var before = Pages.ToArray();
        if (!ListReorder.Move(Pages, source, insertionIndex)) return false;
        RemapPageTargets(before, displayedPage);
        return true;
    }

    internal int RemovePage(PageViewModel page)
    {
        if (Pages.Count <= 1) return 0;
        var before = Pages.ToArray();
        if (!Pages.Remove(page)) return 0;
        return RemapPageTargets(before, null);
    }

    private int RemapPageTargets(PageViewModel[] before, PageConfig? displayedPage)
    {
        // Targets are one-based. Zero means the referenced page was removed.
        var newNumbers = before.Select(page => Pages.IndexOf(page) + 1).ToArray();
        int disabled = 0;
        foreach (var page in Pages) disabled += UpdatePageTargets(page, newNumbers);
        // Absolute jumps on the pad must follow the same destination even with pending editor changes.
        if (displayedPage is not null)
            foreach (var key in displayedPage.Keys)
                if (key.Action is { Type: KeyActionType.SwitchPage, PageSwitchMode: PageSwitchMode.GoTo } jump &&
                    jump.TargetPage >= 1 && jump.TargetPage <= newNumbers.Length)
                    jump.TargetPage = newNumbers[jump.TargetPage - 1];
        return disabled;
    }

    private static int UpdatePageTargets(PageViewModel page, int[] newNumbers)
    {
        int disabled = 0;
        foreach (var key in page.Keys)
        {
            if (key.ActionType == KeyActionType.SwitchPage && key.PageSwitchMode == PageSwitchMode.GoTo &&
                key.TargetPage >= 1 && key.TargetPage <= newNumbers.Length)
            {
                int target = newNumbers[key.TargetPage - 1];
                if (target == 0)
                {
                    key.ActionType = KeyActionType.None;
                    key.PageSwitchMode = PageSwitchMode.Next;
                    key.TargetPage = 1;
                    disabled++;
                }
                else key.TargetPage = target;
            }
            if (key.FolderPage is not null) disabled += UpdatePageTargets(key.FolderPage, newNumbers);
        }
        return disabled;
    }

    public ProfileConfig ToModel(bool forExport = false) => new()
    {
        Name = Name,
        Pages = Pages.Select(p => p.ToModel(forExport)).ToList()
    };
}
