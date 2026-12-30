using System.Text.Json;
using System.Text.Json.Nodes;

namespace Lumi.Core.Tools;

/// <summary>問題卡的一個選項（FT-09）。</summary>
public sealed record UserQuestionOption(string Label, string? Description);

/// <summary>問題卡的一題。<paramref name="Header"/> 是很短的標籤（可以沒有）。每題最後固定有「其他」，不在 <paramref name="Options"/> 裡。</summary>
public sealed record UserQuestion(string Question, string? Header, IReadOnlyList<UserQuestionOption> Options, bool MultiSelect);

/// <summary><c>ask_user</c> 的確認內容：1～4 題。</summary>
public sealed record UserQuestionProposal(IReadOnlyList<UserQuestion> Questions);

/// <summary>一題的回答。<paramref name="Selected"/> 是選到的選項文字；<paramref name="OtherText"/> 是「其他」自己輸入的內容（沒有是 null）。</summary>
public sealed record UserQuestionAnswer(int QuestionIndex, IReadOnlyList<string> Selected, string? OtherText);

/// <summary>
/// <c>ask_user</c> 的參數欄位與上限（fx-batch5 D7、D10）。<see cref="Answers"/> 只能由確認卡寫入；
/// 沒有修改後參數時 <c>ConversationService</c> 用 <see cref="RemoveAnswers"/> 拿掉模型自己填的。
/// </summary>
public static class UserQuestionFields
{
    public const string Answers = "answers";
    public const int MaxQuestions = 4;
    public const int MinOptions = 2;
    public const int MaxOptions = 4;
    public const int MaxQuestionLength = 300;
    public const int MaxLabelLength = 50;
    public const int MaxDescriptionLength = 150;
    public const int MaxOtherTextLength = 1000;

    /// <summary>移除參數 JSON 裡的 <see cref="Answers"/>；不是 JSON 物件就原樣回傳（工具自己會回錯誤）。</summary>
    public static string RemoveAnswers(string argumentsJson)
    {
        if (Parse(argumentsJson) is not { } obj || !obj.Remove(Answers))
            return argumentsJson;
        return obj.ToJsonString();
    }

    /// <summary>把回答寫進參數 JSON（覆蓋原本的 <see cref="Answers"/>）：<c>[{"question_index":0,"selected":["A"],"other_text":null}]</c>。不是 JSON 物件就原樣回傳。</summary>
    public static string WithAnswers(string argumentsJson, IReadOnlyList<UserQuestionAnswer> answers)
    {
        if (Parse(argumentsJson) is not { } obj)
            return argumentsJson;
        var array = new JsonArray();
        foreach (var answer in answers)
        {
            var selected = new JsonArray();
            foreach (var label in answer.Selected)
                selected.Add(label);
            array.Add(new JsonObject
            {
                ["question_index"] = answer.QuestionIndex,
                ["selected"] = selected,
                ["other_text"] = answer.OtherText,
            });
        }
        obj[Answers] = array;
        return obj.ToJsonString();
    }

    private static JsonObject? Parse(string argumentsJson)
    {
        try
        {
            return JsonNode.Parse(argumentsJson) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
