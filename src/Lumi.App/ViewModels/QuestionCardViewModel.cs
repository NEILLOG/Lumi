using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Lumi.Core.Tools;

namespace Lumi.App.ViewModels;

/// <summary>
/// 問題卡的一題（FT-09，<c>ask_user</c>）。單選題選一個選項時，同題其他選項與「其他」取消；
/// 選「其他」時所有選項取消。複選題各自獨立。「其他」必須有文字才算回答。
/// </summary>
public partial class QuestionItemViewModel : ObservableObject
{
    private readonly Action _answerChanged;

    public QuestionItemViewModel(int index, UserQuestion question, Action answerChanged)
    {
        Index = index;
        Question = question.Question;
        Header = question.Header ?? "";
        MultiSelect = question.MultiSelect;
        _answerChanged = answerChanged;
        foreach (var option in question.Options)
            Options.Add(new QuestionOptionViewModel(this, option));
    }

    /// <summary>題號（從 0 起算），寫回回答時用。</summary>
    public int Index { get; }

    public string Question { get; }

    /// <summary>很短的標籤（可以沒有）。</summary>
    public string Header { get; }

    public bool HasHeader => Header.Length > 0;

    public bool MultiSelect { get; }

    public ObservableCollection<QuestionOptionViewModel> Options { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAnswered))]
    private bool _otherSelected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAnswered))]
    private string _otherText = "";

    public bool IsAnswered => Options.Any(o => o.IsSelected) || (OtherSelected && OtherText.Trim().Length > 0);

    /// <summary>單選題：選了「其他」時，選項全部取消。</summary>
    partial void OnOtherSelectedChanged(bool value)
    {
        if (value && !MultiSelect)
            foreach (var option in Options)
                option.IsSelected = false;
        _answerChanged();
    }

    /// <summary>「其他」的文字超過上限就截斷（輸入框也有 MaxLength，這裡防止貼上超過）。</summary>
    partial void OnOtherTextChanged(string value)
    {
        if (value.Length > UserQuestionFields.MaxOtherTextLength)
            OtherText = value[..UserQuestionFields.MaxOtherTextLength];
    }

    /// <summary>選項的選取變更：單選題時，選了一個就取消同題其他的選項與「其他」。</summary>
    internal void OnOptionSelectionChanged(QuestionOptionViewModel changed)
    {
        if (changed.IsSelected && !MultiSelect)
        {
            foreach (var option in Options.Where(o => o != changed))
                option.IsSelected = false;
            OtherSelected = false;
        }
        _answerChanged();
    }

    /// <summary>這題的回答（寫回 <c>ask_user</c> 的參數）。只在 <see cref="IsAnswered"/> 為 true 時呼叫才有意義。</summary>
    public UserQuestionAnswer ToAnswer()
    {
        var selected = Options.Where(o => o.IsSelected).Select(o => o.Label).ToList();
        var other = OtherSelected ? OtherText.Trim() : null;
        return new UserQuestionAnswer(Index, selected, other is { Length: > 0 } ? other : null);
    }
}

/// <summary>問題卡的一個選項：標籤、說明（可以沒有）與是否選取。</summary>
public partial class QuestionOptionViewModel : ObservableObject
{
    private readonly QuestionItemViewModel _owner;

    internal QuestionOptionViewModel(QuestionItemViewModel owner, UserQuestionOption option)
    {
        _owner = owner;
        Label = option.Label;
        Description = option.Description ?? "";
    }

    public string Label { get; }

    /// <summary>選項文字下方一行的說明（muted caption）；沒有就是空字串。</summary>
    public string Description { get; }

    public bool HasDescription => Description.Length > 0;

    [ObservableProperty]
    private bool _isSelected;

    partial void OnIsSelectedChanged(bool value) => _owner.OnOptionSelectionChanged(this);
}
