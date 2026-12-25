using Avalonia.Controls;
using Avalonia.Input;
using Elio.Core;
using Elio.UI;

namespace Elio.Tests;

/// <summary>What an AI tool in the window may do without another question, and how the question is put.</summary>
[Collection(WindowCollection.Name)]
public sealed class AiQuestionsTests(WindowFixture app)
{
    private static readonly HostEntry Web = new() { Name = "web", Address = "10.0.0.5" }, Db = new() { Name = "db", Address = "10.0.0.6" };

    private static McpRequest Run(string command, HostEntry? server = null) => new(McpStep.RunCommand, server ?? Web, command);

    private static Task<bool> Ask(AiQuestions questions, McpRequest request) => questions.AskAsync(request, CancellationToken.None);

    [Fact]
    public void Questions_AreAnsweredOneByOneInTheirOrder() => app.Run(window =>
    {
        var questions = new AiQuestions();
        int changes = 0;
        questions.Changed += () => changes++;
        McpRequest first = Run("one"), second = Run("two");

        Task<bool> one = Ask(questions, first), two = Ask(questions, second);
        Assert.Same(first, questions.Current);
        Assert.Equal((2, 2), (questions.Count, changes));

        // An answer that was meant for a question that is not the one asked now counts for nothing.
        questions.Answer(second, AiAnswer.UntilItEnds);
        Assert.False(one.IsCompleted || two.IsCompleted);

        questions.Answer(first, AiAnswer.No);
        Assert.False(WindowDriver.Answer(one));
        Assert.Same(second, questions.Current);
        questions.Answer(second, AiAnswer.Once);
        Assert.True(WindowDriver.Answer(two));
        Assert.Null(questions.Current);

        // Once is once.
        Assert.False(Ask(questions, Run("two")).IsCompleted);
    });

    [Theory]
    [InlineData(nameof(McpStep.RunCommand), "RunCommand ReadFile ListFolder")] // A command can read any file.
    [InlineData(nameof(McpStep.ReadFile), "ReadFile ListFolder")]
    [InlineData(nameof(McpStep.ListFolder), "ReadFile ListFolder")]
    [InlineData(nameof(McpStep.SendFile), "SendFile SaveFile")]
    [InlineData(nameof(McpStep.SaveFile), "SendFile SaveFile")]
    [InlineData(nameof(McpStep.ReadTerminal), "ReadTerminal")]
    public void WhatIsAllowedUntilItEnds_IsThatKindOnThatServer(string allowed, string covered) => app.Run(window =>
    {
        foreach (McpStep step in Enum.GetValues<McpStep>())
        {
            var questions = new AiQuestions();
            McpRequest given = new(Enum.Parse<McpStep>(allowed), Web, "x");
            _ = Ask(questions, given);
            questions.Answer(given, AiAnswer.UntilItEnds);

            Assert.Equal(covered.Split(' ').Contains(step.ToString()), Ask(questions, new McpRequest(step, Web, "y")).IsCompleted);
            Assert.False(Ask(questions, new McpRequest(step, Db, "y")).IsCompleted);
        }
    });

    [Fact]
    public void WhatIsAllowedUntilItEnds_AnswersThoseThatWaitForTheSame() => app.Run(window =>
    {
        var questions = new AiQuestions();
        McpRequest first = Run("one"), other = Run("three", Db);
        Task<bool> one = Ask(questions, first), two = Ask(questions, Run("two")), three = Ask(questions, other);

        questions.Answer(first, AiAnswer.UntilItEnds);

        Assert.True(WindowDriver.Answer(one) && WindowDriver.Answer(two));
        Assert.False(three.IsCompleted);
        Assert.Same(other, questions.Current);
        Assert.Equal(1, questions.Count);
    });

    [Fact]
    public void AQuestionThatIsTakenBack_IsNotAskedAnyMore() => app.Run(window =>
    {
        var questions = new AiQuestions();
        using var cancel = new CancellationTokenSource();
        Task<bool> one = questions.AskAsync(Run("one"), cancel.Token);
        McpRequest second = Run("two");
        _ = Ask(questions, second);

        cancel.Cancel();
        window.Settle();

        Assert.True(one.IsCanceled);
        Assert.Same(second, questions.Current);
        Assert.Throws<OperationCanceledException>(() => questions.AskAsync(Run("three"), cancel.Token).GetAwaiter().GetResult());
    });

    [Fact]
    public void OnceTheToolHasEnded_NothingIsAllowed() => app.Run(window =>
    {
        var questions = new AiQuestions();
        McpRequest first = Run("one");
        _ = Ask(questions, first);
        questions.Answer(first, AiAnswer.UntilItEnds);
        Task<bool> waiting = Ask(questions, Run("two", Db));

        questions.Close();

        Assert.False(WindowDriver.Answer(waiting));
        Assert.False(WindowDriver.Answer(Ask(questions, Run("three"))));
        Assert.Null(questions.Current);
    });

    // ---- The card the question is on ----------------------------------------------------------

    private void WithCard(Action<WindowDriver, AiQuestionCard, List<AiAnswer>> test) => app.Run(window =>
    {
        TimeSpan settling = AiQuestionCard.Settling;
        AiQuestionCard.Settling = TimeSpan.Zero;
        var card = new AiQuestionCard { TallestText = 100 };
        var answers = new List<AiAnswer>();
        card.Answered += (_, answer) => answers.Add(answer);
        var own = new Window { Content = new Panel { Children = { card } }, Width = 500, Height = 600 };
        own.Show();
        try
        {
            test(window, card, answers);
        }
        finally
        {
            own.Close();
            AiQuestionCard.Settling = settling;
        }
    });

    private static T In<T>(WindowDriver window, AiQuestionCard card, string tag) where T : Control => window.Find<T>(tag, card);

    [Fact]
    public void TheCard_ShowsExactlyWhatIsAsked() => WithCard((window, card, answers) =>
    {
        card.Show("A tool", Run("rm -rf ~/x\u200b\nuptime"), "deploy@10.0.0.5", 0);
        window.Settle();

        Assert.Equal(L.T("{0} wants to run a command on {1}", "A tool", "web"), In<TextBlock>(window, card, "ai-question").Text);
        Assert.Equal("deploy@10.0.0.5", In<TextBlock>(window, card, "ai-question-where").Text);
        Assert.Equal("rm -rf ~/x⟨U+200B⟩\nuptime", In<TextBlock>(window, card, "ai-question-text").Text);
        Assert.Contains(L.T("Allow every command on {0} until {1} ends", "web", "A tool"), WindowDriver.Texts(card));
        Assert.Empty(window.All<TextBlock>("ai-question-note", card));
        Assert.Empty(window.All<TextBlock>("ai-question-more", card));
        Assert.Empty(window.All<TextBlock>("ai-question-others", card));

        window.Click(In<Button>(window, card, "ai-once"));
        window.Click(In<Button>(window, card, "ai-always"));
        window.Click(In<Button>(window, card, "ai-no"));
        Assert.Equal([AiAnswer.Once, AiAnswer.UntilItEnds, AiAnswer.No], answers);

        card.Show("A tool", null, string.Empty, 0);
        window.Settle();
        Assert.False(card.IsVisible);
    });

    [Fact]
    public void WhatElseIsToBeKnown_IsSaid() => WithCard((window, card, _) =>
    {
        card.Show("A tool", new McpRequest(McpStep.ReadTerminal, Web, string.Empty) { Lines = 200 }, "deploy@10.0.0.5", 1);
        window.Settle();
        Assert.Equal(L.T("The last {0} lines, with whatever is in them.", 200), In<TextBlock>(window, card, "ai-question-note").Text);
        Assert.Equal(L.T("One more question waits behind this one."), In<TextBlock>(window, card, "ai-question-others").Text);
        Assert.Empty(window.All<TextBlock>("ai-question-text", card));
        Assert.True(In<Button>(window, card, "ai-once").IsEnabled);

        card.Show("A tool", new McpRequest(McpStep.SendFile, Web, "a\n→ b") { Replaces = true }, string.Empty, 4);
        window.Settle();
        Assert.Equal(L.T("A file that is already there is replaced."), In<TextBlock>(window, card, "ai-question-note").Text);
        Assert.Equal(L.T("{0} more questions wait behind this one.", 4), In<TextBlock>(window, card, "ai-question-others").Text);
        Assert.Empty(window.All<TextBlock>("ai-question-where", card));
    });

    // The point of a long command can be in its last line.
    [Fact]
    public void ALongCommand_CanOnlyBeAllowedOnceItsEndWasSeen() => WithCard((window, card, answers) =>
    {
        card.Show("A tool", Run(string.Join('\n', Enumerable.Range(1, 60).Select(i => $"echo {i}")) + "\nrm -rf /"), string.Empty, 0);
        window.Settle();

        Assert.False(In<Button>(window, card, "ai-once").IsEnabled);
        Assert.False(In<Button>(window, card, "ai-always").IsEnabled);
        window.Find<TextBlock>("ai-question-more", card);
        window.Click(In<Button>(window, card, "ai-no"));
        Assert.Equal([AiAnswer.No], answers);

        var scroll = (ScrollViewer)In<TextBlock>(window, card, "ai-question-text").Parent!;
        scroll.Offset = new Avalonia.Vector(0, scroll.Extent.Height / 2);
        window.Settle();
        Assert.False(In<Button>(window, card, "ai-once").IsEnabled);

        scroll.ScrollToEnd();
        window.Settle();
        Assert.True(In<Button>(window, card, "ai-once").IsEnabled);
        Assert.Empty(window.All<TextBlock>("ai-question-more", card));

        // Seen is seen, but the next one starts over.
        scroll.ScrollToHome();
        window.Settle();
        Assert.True(In<Button>(window, card, "ai-once").IsEnabled);
        card.Show("A tool", Run(string.Join('\n', Enumerable.Range(1, 60))), string.Empty, 0);
        window.Settle();
        Assert.False(In<Button>(window, card, "ai-once").IsEnabled);
        Assert.Equal(0, scroll.Offset.Y);
    });

    [Fact]
    public void AClickThatWasOnItsWay_AnswersNothing() => WithCard((window, card, answers) =>
    {
        AiQuestionCard.Settling = TimeSpan.FromMinutes(5);
        card.Show("A tool", Run("uptime"), string.Empty, 0);
        window.Settle();
        window.Click(In<Button>(window, card, "ai-once"));
        window.Click(In<Button>(window, card, "ai-no"));
        Assert.Empty(answers);

        AiQuestionCard.Settling = TimeSpan.Zero;
        window.Click(In<Button>(window, card, "ai-once"));
        Assert.Equal([AiAnswer.Once], answers);
    });

    [Fact]
    public void Escape_LeavesTheQuestionOpen() => WithCard((window, card, answers) =>
    {
        int left = 0;
        card.Left += () => left++;
        card.Show("A tool", Run("uptime"), string.Empty, 0);
        window.Settle();
        card.TakeKeyboard();
        Assert.True(In<Button>(window, card, "ai-no").IsFocused);

        var top = (Window)TopLevel.GetTopLevel(card)!;
        Avalonia.Headless.HeadlessWindowExtensions.KeyPressQwerty(top, PhysicalKey.Escape, RawInputModifiers.None);

        Assert.Equal(1, left);
        Assert.Empty(answers);
        Assert.True(card.IsVisible);
    });
}
