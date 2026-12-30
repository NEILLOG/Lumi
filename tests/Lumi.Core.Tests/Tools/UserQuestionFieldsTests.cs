using System.Text.Json.Nodes;
using Lumi.Core.Tools;

namespace Lumi.Core.Tests.Tools;

public class UserQuestionFieldsTests
{
    [Fact]
    public void RemoveAnswers_RemovesField()
    {
        var json = UserQuestionFields.RemoveAnswers("""{"questions":[],"answers":[{"question_index":0,"selected":["A"]}]}""");

        var obj = JsonNode.Parse(json)!.AsObject();
        Assert.False(obj.ContainsKey(UserQuestionFields.Answers));
        Assert.True(obj.ContainsKey("questions"));
    }

    [Fact]
    public void RemoveAnswers_NotJson_ReturnsAsIs()
    {
        const string broken = "{不是 json";

        Assert.Equal(broken, UserQuestionFields.RemoveAnswers(broken));
    }

    [Fact]
    public void WithAnswers_WritesSnakeCaseArray()
    {
        var answers = new[]
        {
            new UserQuestionAnswer(0, ["快速版", "完整版"], "要有圖表"),
            new UserQuestionAnswer(1, [], null),
        };

        var json = UserQuestionFields.WithAnswers("""{"questions":[]}""", answers);

        var array = JsonNode.Parse(json)!["answers"]!.AsArray();
        Assert.Equal(2, array.Count);
        Assert.Equal(0, array[0]!["question_index"]!.GetValue<int>());
        Assert.Equal(["快速版", "完整版"], array[0]!["selected"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal("要有圖表", array[0]!["other_text"]!.GetValue<string>());
        Assert.Equal(1, array[1]!["question_index"]!.GetValue<int>());
        Assert.Empty(array[1]!["selected"]!.AsArray());
        Assert.Null(array[1]!["other_text"]);
    }
}
