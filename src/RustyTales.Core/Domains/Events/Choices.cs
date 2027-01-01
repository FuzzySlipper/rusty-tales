using RustyTales.Core.Campaigns;
using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Domains;

/// <summary>An event chain's choices: a menu's offered options, and choose answering a menu or a member-chosen check or payment.</summary>
public sealed class Choices(CampaignRunner runner)
{
    private CampaignState State => runner.State;

    private RuleSet Rules => runner.Rules;

    /// <summary>Opens a menu event: its offered options, and the chain waits for choose.</summary>
    internal void Open(Definition menu, List<PlayFact> facts)
    {
        List<(int Number, string Label, int Index)> offered = Offered(menu);
        facts.Add(new MenuFact(menu.Json.GetProperty("text").GetString()!, offered.Select(option => (option.Number, option.Label)).ToList()));
        State.PendingMenu = menu;
    }

    /// <summary>Opens a typed-answer or bound-input prompt event: emits the prompt text without leaking answers, and waits for <c>answer &lt;value&gt;</c> or <c>cancel</c>.</summary>
    internal void OpenPrompt(Definition prompt, List<PlayFact> facts)
    {
        facts.Add(BuildPromptFact(prompt));
        State.PendingPrompt = prompt;
    }

    /// <summary>The waiting typed-answer or bound-input prompt, or null when none is open.</summary>
    public PromptFact? CurrentPrompt() => State.PendingPrompt is Definition prompt
        ? BuildPromptFact(prompt)
        : null;

    private static PromptFact BuildPromptFact(Definition prompt)
    {
        string text = prompt.Json.GetProperty("text").GetString()!;
        bool allowCancel = PromptAllowsCancel(prompt);
        string kind = prompt.Json.GetProperty("kind").GetString()!;
        if (kind == ChoicesDomain.InputNumber.Name)
        {
            int? min = prompt.Json.TryGetProperty("min", out JsonElement minEl) && minEl.TryGetInt32(out int lo) ? lo : null;
            int? max = prompt.Json.TryGetProperty("max", out JsonElement maxEl) && maxEl.TryGetInt32(out int hi) ? hi : null;
            string? def = prompt.Json.TryGetProperty("default", out JsonElement defEl) && defEl.TryGetInt32(out int dv)
                ? dv.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : null;
            return new PromptFact(text, allowCancel, "number", min, max, null, def);
        }

        if (kind == ChoicesDomain.InputText.Name)
        {
            int? maxLen = prompt.Json.TryGetProperty("max_length", out JsonElement lenEl) && lenEl.TryGetInt32(out int len) ? len : null;
            string? def = prompt.Json.TryGetProperty("default", out JsonElement defEl) && defEl.ValueKind == JsonValueKind.String
                ? defEl.GetString()
                : null;
            return new PromptFact(text, allowCancel, "text", null, null, maxLen, def);
        }

        return new PromptFact(text, allowCancel);
    }

    /// <summary>Whether the given prompt event allows cancellation (default <see langword="true"/>).</summary>
    public static bool PromptAllowsCancel(Definition prompt) =>
        !prompt.Json.TryGetProperty("allow_cancel", out JsonElement allowCancel) || allowCancel.GetBoolean();

    /// <summary>Normalizes a typed or authored answer: trims, collapses internal whitespace runs to a single space, and lowercases.</summary>
    public static string NormalizeAnswer(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "";
        }

        System.Text.StringBuilder normalized = new(text.Length);
        bool inSpace = false;
        foreach (char c in text.Trim())
        {
            if (char.IsWhiteSpace(c))
            {
                if (!inSpace)
                {
                    normalized.Append(' ');
                    inSpace = true;
                }
            }
            else
            {
                normalized.Append(char.ToLowerInvariant(c));
                inSpace = false;
            }
        }

        return normalized.ToString();
    }

    internal void Answer(string rawAnswer, DiceRoller dice, List<PlayFact> facts)
    {
        if (State.PendingPrompt is not Definition prompt)
        {
            facts.Add(new RefusedFact("there is no prompt waiting for an answer."));
            return;
        }

        string kind = prompt.Json.GetProperty("kind").GetString()!;
        if (kind == ChoicesDomain.InputNumber.Name)
        {
            AnswerInputNumber(prompt, rawAnswer, dice, facts);
            return;
        }

        if (kind == ChoicesDomain.InputText.Name)
        {
            AnswerInputText(prompt, rawAnswer, dice, facts);
            return;
        }

        string normalized = NormalizeAnswer(rawAnswer);
        if (normalized.Length == 0)
        {
            facts.Add(new RefusedFact("type an answer: answer <text>."));
            return;
        }

        bool matched = false;
        foreach (JsonElement candidate in prompt.Json.GetProperty("answers").EnumerateArray())
        {
            if (string.Equals(NormalizeAnswer(candidate.GetString()!), normalized, StringComparison.Ordinal))
            {
                matched = true;
                break;
            }
        }

        string displayAnswer = rawAnswer.Trim();
        bool speakerBound = InteractionDomain.Find(State.Domains)?.SpeakerBoundWait == true;
        if (InteractionDomain.Find(State.Domains) is AskWait promptWait)
        {
            promptWait.SpeakerBoundWait = false;
        }

        if (matched)
        {
            State.PendingPrompt = null;
            facts.Add(new AnsweredFact(displayAnswer, Matched: true));
            Definition? successNext = prompt.Json.TryGetProperty("on_success", out _)
                ? Rules.Reference(prompt, "$.on_success")
                : (prompt.Json.TryGetProperty("next", out _) ? Rules.Reference(prompt, "$.next") : null);
            if (successNext is not null)
            {
                if (speakerBound)
                {
                    runner.Asking.RunInSpeakerInteraction(() => runner.Chain.Run(successNext, dice, facts));
                }
                else
                {
                    runner.Chain.Run(successNext, dice, facts);
                }
            }

            if (speakerBound && InteractionDomain.Find(State.Domains) is AskWait afterMatch && State.PendingAsk is null && !afterMatch.SpeakerBoundWait)
            {
                afterMatch.Session = null;
            }

            return;
        }

        bool retry = prompt.Json.TryGetProperty("retry", out JsonElement retryEl) && retryEl.GetBoolean();
        State.PendingPrompt = null;
        facts.Add(new AnsweredFact(displayAnswer, Matched: false));
        if (prompt.Json.TryGetProperty("failure_text", out JsonElement failureTextEl) && !string.IsNullOrEmpty(failureTextEl.GetString()))
        {
            facts.Add(new TextFact(failureTextEl.GetString()!));
        }

        if (prompt.Json.TryGetProperty("on_failure", out _))
        {
            Definition failNext = Rules.Reference(prompt, "$.on_failure");
            if (speakerBound)
            {
                runner.Asking.RunInSpeakerInteraction(() => runner.Chain.Run(failNext, dice, facts));
            }
            else
            {
                runner.Chain.Run(failNext, dice, facts);
            }
        }
        else if (retry && !prompt.Json.TryGetProperty("failure_text", out _))
        {
            facts.Add(new TextFact("That is not the right answer."));
        }

        bool reopens = retry && runner.ReopenAfterActivity(prompt);
        if (reopens || (retry && !State.Ended && !runner.IsAwaitingInput()))
        {
            State.PendingPrompt = reopens ? null : prompt;
            if (speakerBound && InteractionDomain.Find(State.Domains) is AskWait retryWait)
            {
                retryWait.SpeakerBoundWait = true;
            }
        }
        else if (speakerBound && InteractionDomain.Find(State.Domains) is AskWait afterFail && State.PendingAsk is null && !afterFail.SpeakerBoundWait)
        {
            afterFail.Session = null;
        }
    }

    private void AnswerInputNumber(Definition prompt, string rawAnswer, DiceRoller dice, List<PlayFact> facts)
    {
        string trimmed = rawAnswer.Trim();
        int value;
        if (trimmed.Length == 0)
        {
            if (prompt.Json.TryGetProperty("default", out JsonElement defEl) && defEl.TryGetInt32(out int defVal))
            {
                value = defVal;
            }
            else
            {
                facts.Add(new RefusedFact("enter a whole number: answer <number>."));
                return;
            }
        }
        else if (!int.TryParse(trimmed, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out value))
        {
            facts.Add(new RefusedFact($"'{trimmed}' is not a valid whole number. Enter a whole number: answer <number>."));
            return;
        }

        int? min = prompt.Json.TryGetProperty("min", out JsonElement minEl) && minEl.TryGetInt32(out int lo) ? lo : null;
        int? max = prompt.Json.TryGetProperty("max", out JsonElement maxEl) && maxEl.TryGetInt32(out int hi) ? hi : null;
        if ((min is int loVal && value < loVal) || (max is int hiVal && value > hiVal))
        {
            string range = min is int rLo && max is int rHi
                ? $"between {rLo} and {rHi}"
                : min is int rLoOnly
                    ? $"at least {rLoOnly}"
                    : $"at most {max!.Value}";
            facts.Add(new RefusedFact($"{value} is out of range; enter a whole number {range}."));
            return;
        }

        CompleteBoundInput(
            prompt,
            Kernel.Expressions.Value.Of(value),
            value.ToString(System.Globalization.CultureInfo.InvariantCulture),
            dice,
            facts);
    }

    private void AnswerInputText(Definition prompt, string rawAnswer, DiceRoller dice, List<PlayFact> facts)
    {
        string trimmed = rawAnswer.Trim();
        if (trimmed.Length == 0)
        {
            if (prompt.Json.TryGetProperty("default", out JsonElement defEl) && defEl.ValueKind == JsonValueKind.String)
            {
                trimmed = defEl.GetString()!;
            }
            else if (!(prompt.Json.TryGetProperty("allow_empty", out JsonElement emptyEl) && emptyEl.GetBoolean()))
            {
                facts.Add(new RefusedFact("type an answer: answer <text>."));
                return;
            }
        }

        if (prompt.Json.TryGetProperty("max_length", out JsonElement lenEl) && lenEl.TryGetInt32(out int maxLen) && trimmed.Length > maxLen)
        {
            facts.Add(new RefusedFact($"answer is too long ({trimmed.Length} characters; maximum is {maxLen})."));
            return;
        }

        CompleteBoundInput(prompt, Kernel.Expressions.Value.Of(trimmed), trimmed, dice, facts);
    }

    private void CompleteBoundInput(Definition prompt, Kernel.Expressions.Value boundValue, string displayAnswer, DiceRoller dice, List<PlayFact> facts)
    {
        bool speakerBound = InteractionDomain.Find(State.Domains)?.SpeakerBoundWait == true;
        if (InteractionDomain.Find(State.Domains) is AskWait promptWait)
        {
            promptWait.SpeakerBoundWait = false;
        }

        State.PendingPrompt = null;
        Definition variableDef = Rules.Reference(prompt, "$.bind");
        runner.SetVariable(variableDef, boundValue, facts);
        facts.Add(new AnsweredFact(displayAnswer, Matched: true));

        Definition? next = prompt.Json.TryGetProperty("next", out _) ? Rules.Reference(prompt, "$.next") : null;
        if (next is not null)
        {
            if (speakerBound)
            {
                runner.Asking.RunInSpeakerInteraction(() => runner.Chain.Run(next, dice, facts));
            }
            else
            {
                runner.Chain.Run(next, dice, facts);
            }
        }

        if (speakerBound && InteractionDomain.Find(State.Domains) is AskWait afterInput && State.PendingAsk is null && !afterInput.SpeakerBoundWait)
        {
            afterInput.Session = null;
        }
    }

    internal void CancelPrompt(DiceRoller dice, List<PlayFact> facts)
    {
        if (runner.Advancement.Pending is not null)
        {
            runner.Advancement.Cancel(dice, facts);
            return;
        }

        if (State.PendingPrompt is not Definition prompt)
        {
            facts.Add(new RefusedFact("there is no prompt to cancel."));
            return;
        }

        if (!PromptAllowsCancel(prompt))
        {
            facts.Add(new RefusedFact("you must answer the prompt first (answer <text>)."));
            return;
        }

        bool speakerBound = InteractionDomain.Find(State.Domains)?.SpeakerBoundWait == true;
        if (InteractionDomain.Find(State.Domains) is AskWait cancelWait)
        {
            cancelWait.SpeakerBoundWait = false;
        }

        State.PendingPrompt = null;
        facts.Add(new AnsweredFact("", Matched: false, Cancelled: true));
        if (prompt.Json.TryGetProperty("cancel_text", out JsonElement cancelTextEl) && !string.IsNullOrEmpty(cancelTextEl.GetString()))
        {
            facts.Add(new TextFact(cancelTextEl.GetString()!));
        }

        if (prompt.Json.TryGetProperty("on_cancel", out _))
        {
            Definition cancelNext = Rules.Reference(prompt, "$.on_cancel");
            if (speakerBound)
            {
                runner.Asking.RunInSpeakerInteraction(() => runner.Chain.Run(cancelNext, dice, facts));
            }
            else
            {
                runner.Chain.Run(cancelNext, dice, facts);
            }
        }

        if (speakerBound && InteractionDomain.Find(State.Domains) is AskWait afterCancel && State.PendingAsk is null && !afterCancel.SpeakerBoundWait)
        {
            afterCancel.Session = null;
        }
    }

    internal void Choose(int number, DiceRoller dice, List<PlayFact> facts)
    {
        if (runner.Advancement.Pending is not null)
        {
            runner.Advancement.Choose(number, dice, facts);
            return;
        }

        if (State.PendingCheck is Definition pendingCheck)
        {
            if (number < 1 || number > State.Party.Count)
            {
                facts.Add(new RefusedFact($"{number} is not an active party member: choose 1 to {State.Party.Count}."));
                return;
            }

            bool checkSpeakerBound = InteractionDomain.Find(State.Domains)?.SpeakerBoundWait == true;
            if (InteractionDomain.Find(State.Domains) is AskWait checkWait)
            {
                checkWait.SpeakerBoundWait = false;
            }

            State.PendingCheck = null;
            facts.Add(new ChoseFact(number, State.Party[number - 1].Name));
            if (checkSpeakerBound)
            {
                runner.Asking.RunInSpeakerInteraction(() =>
                {
                    if (runner.SceneEvents.ResolveSceneCheck(pendingCheck, number, dice, facts) is Definition checkNext)
                    {
                        runner.Chain.Run(checkNext, dice, facts);
                    }
                });
            }
            else if (runner.SceneEvents.ResolveSceneCheck(pendingCheck, number, dice, facts) is Definition checkNext)
            {
                runner.Chain.Run(checkNext, dice, facts);
            }

            if (checkSpeakerBound && InteractionDomain.Find(State.Domains) is AskWait afterCheck && State.PendingAsk is null && !afterCheck.SpeakerBoundWait)
            {
                afterCheck.Session = null;
            }

            return;
        }

        if (State.PendingPay is Definition pendingPay)
        {
            if (number < 1 || number > State.Party.Count)
            {
                facts.Add(new RefusedFact($"{number} is not an active party member: choose 1 to {State.Party.Count}."));
                return;
            }

            bool paySpeakerBound = InteractionDomain.Find(State.Domains)?.SpeakerBoundWait == true;
            if (InteractionDomain.Find(State.Domains) is AskWait payWait)
            {
                payWait.SpeakerBoundWait = false;
            }

            State.PendingPay = null;
            facts.Add(new ChoseFact(number, State.Party[number - 1].Name));
            if (paySpeakerBound)
            {
                runner.Asking.RunInSpeakerInteraction(() =>
                {
                    if (runner.Payments.ResolvePay(pendingPay, number, dice, facts) is Definition payNext)
                    {
                        runner.Chain.Run(payNext, dice, facts);
                    }
                });
            }
            else if (runner.Payments.ResolvePay(pendingPay, number, dice, facts) is Definition payNext)
            {
                runner.Chain.Run(payNext, dice, facts);
            }

            if (paySpeakerBound && InteractionDomain.Find(State.Domains) is AskWait afterPay && State.PendingAsk is null && !afterPay.SpeakerBoundWait)
            {
                afterPay.Session = null;
            }

            return;
        }

        if (State.PendingMenu is not Definition menu)
        {
            facts.Add(new RefusedFact("there is nothing to choose."));
            return;
        }

        if (string.Equals(menu.Json.GetProperty("kind").GetString(), EventTypes.SelectMember.Name, StringComparison.Ordinal))
        {
            List<(int Number, string Label, int PartySlot)> memberChoices = runner.SelectMemberOptions(menu);
            (int Number, string Label, int PartySlot)? chosen = memberChoices.FirstOrDefault(option => option.Number == number);
            if (chosen is not (int, string memberLabel, int partySlot) || chosen.Value.Number == 0)
            {
                facts.Add(new RefusedFact($"{number} is not one of the options: {string.Join(", ", memberChoices.Select(option => option.Number))}."));
                return;
            }

            bool selSpeakerBound = InteractionDomain.Find(State.Domains)?.SpeakerBoundWait == true;
            if (InteractionDomain.Find(State.Domains) is AskWait selWait)
            {
                selWait.SpeakerBoundWait = false;
            }

            State.PendingMenu = null;
            State.SelectedMember = partySlot;
            facts.Add(new ChoseFact(number, memberLabel));
            if (runner.Chain.Next(menu, "$.next") is Definition selNext)
            {
                if (selSpeakerBound)
                {
                    runner.Asking.RunInSpeakerInteraction(() => runner.Chain.Run(selNext, dice, facts));
                }
                else
                {
                    runner.Chain.Run(selNext, dice, facts);
                }
            }

            if (selSpeakerBound && InteractionDomain.Find(State.Domains) is AskWait afterSel && State.PendingAsk is null && !afterSel.SpeakerBoundWait)
            {
                afterSel.Session = null;
            }

            return;
        }

        List<(int Number, string Label, int Index)> offered = Offered(menu);
        (int Number, string Label, int Index)? picked = offered.FirstOrDefault(option => option.Number == number);
        if (picked is not (int, string label, int index) || picked.Value.Number == 0)
        {
            facts.Add(new RefusedFact($"{number} is not one of the options: {string.Join(", ", offered.Select(option => option.Number))}."));
            return;
        }

        bool speakerBound = InteractionDomain.Find(State.Domains)?.SpeakerBoundWait == true;
        if (InteractionDomain.Find(State.Domains) is AskWait wait)
        {
            wait.SpeakerBoundWait = false;
        }

        State.PendingMenu = null;
        facts.Add(new ChoseFact(number, label));
        JsonElement option = menu.Json.GetProperty("options")[index];
        if (option.TryGetProperty("next", out _))
        {
            Definition next = Rules.Reference(menu, $"$.options[{index}].next");
            if (speakerBound)
            {
                runner.Asking.RunInSpeakerInteraction(() => runner.Chain.Run(next, dice, facts));
            }
            else
            {
                runner.Chain.Run(next, dice, facts);
            }
        }

        if (speakerBound && InteractionDomain.Find(State.Domains) is AskWait afterWait && State.PendingAsk is null && !afterWait.SpeakerBoundWait)
        {
            afterWait.Session = null;
        }
    }

    /// <summary>The waiting menu's prompt text and numbered options, or null when no menu waits.</summary>
    public MenuFact? CurrentMenu()
    {
        if (runner.Advancement.CurrentMenu() is MenuFact advMenu)
        {
            return advMenu;
        }

        if (State.PendingCheck is Definition pendingCheck)
        {
            Definition check = Rules.Reference(pendingCheck, "$.check");
            string prompt = pendingCheck.Json.TryGetProperty("prompt", out JsonElement promptEl) && !string.IsNullOrWhiteSpace(promptEl.GetString())
                ? promptEl.GetString()!
                : $"Who attempts {check.Name}?";
            return new MenuFact(prompt, runner.SceneEvents.CheckMemberOptions(pendingCheck));
        }

        if (State.PendingPay is Definition pendingPay)
        {
            string prompt = pendingPay.Json.TryGetProperty("prompt", out JsonElement promptEl) && !string.IsNullOrWhiteSpace(promptEl.GetString())
                ? promptEl.GetString()!
                : "Who pays?";
            return new MenuFact(prompt, runner.Payments.PayMemberOptions(pendingPay));
        }

        if (State.PendingMenu is Definition menu)
        {
            if (string.Equals(menu.Json.GetProperty("kind").GetString(), EventTypes.SelectMember.Name, StringComparison.Ordinal))
            {
                string prompt = menu.Json.TryGetProperty("prompt", out JsonElement promptEl) && !string.IsNullOrWhiteSpace(promptEl.GetString())
                    ? promptEl.GetString()!
                    : "Choose a party member:";
                return new MenuFact(
                    prompt,
                    runner.SelectMemberOptions(menu).Select(option => (option.Number, option.Label)).ToList());
            }

            return new MenuFact(
                menu.Json.GetProperty("text").GetString()!,
                Offered(menu).Select(option => (option.Number, option.Label)).ToList());
        }

        return null;
    }

    /// <summary>The waiting menu's options, numbered as <c>choose</c> takes them; empty when no menu waits.</summary>
    public IReadOnlyList<(int Number, string Label)> Options()
    {
        if (runner.Advancement.Pending is PendingAdvancementState pendingAdv)
        {
            return pendingAdv.Options.Select((opt, idx) => (idx + 1, opt.Label)).ToList();
        }

        if (State.PendingCheck is Definition pendingCheck)
        {
            return runner.SceneEvents.CheckMemberOptions(pendingCheck);
        }

        if (State.PendingPay is Definition pendingPay)
        {
            return runner.Payments.PayMemberOptions(pendingPay);
        }

        if (State.PendingMenu is Definition menu)
        {
            return string.Equals(menu.Json.GetProperty("kind").GetString(), EventTypes.SelectMember.Name, StringComparison.Ordinal)
                ? runner.SelectMemberOptions(menu).Select(option => (option.Number, option.Label)).ToList()
                : Offered(menu).Select(option => (option.Number, option.Label)).ToList();
        }

        return [];
    }

    internal List<(int Number, string Label, int Index)> Offered(Definition menu)
    {
        List<(int, string, int)> offered = [];
        int index = 0;
        foreach (JsonElement option in menu.Json.GetProperty("options").EnumerateArray())
        {
            if (!option.TryGetProperty("when", out _) || runner.Evaluate(menu, $"$.options[{index}].when", null).Boolean)
            {
                offered.Add((offered.Count + 1, option.GetProperty("label").GetString()!, index));
            }

            index++;
        }

        return offered;
    }
}
