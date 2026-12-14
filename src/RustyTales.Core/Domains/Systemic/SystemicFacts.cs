using RustyTales.Kernel.Facts;

namespace RustyTales.Core.Domains.Systemic;

/// <summary>Records one stimulus delivery through the unified <c>DeliverStimulus</c> pipeline.</summary>
public sealed record StimulusDeliveredFact(
    string Stimulus,
    decimal RawAmount,
    decimal EffectiveAmount,
    string TargetPlace,
    string TargetName,
    string? SourcePlace = null) : PlayFact
{
    public override string Kind => "stimulus.delivered";

    public override string Describe() => SourcePlace is null
        ? $"{TargetName} receives {EffectiveAmount} {Stimulus} (raw {RawAmount})."
        : $"{TargetName} receives {EffectiveAmount} {Stimulus} from {SourcePlace} (raw {RawAmount}).";
}

/// <summary>Records a systemic condition application, end, replacement, accumulation step, or entity transformation.</summary>
public sealed record ConditionTransitionFact(
    string HolderPlace,
    string HolderName,
    string? FromCondition,
    string? ToCondition,
    string? TransformedTo,
    string Reason,
    decimal? AccumulatedValue = null,
    decimal? AccumulatedTarget = null) : PlayFact
{
    public override string Kind => "condition.transition";

    public override string Describe()
    {
        if (TransformedTo is not null)
        {
            return $"{HolderName} transforms into {TransformedTo} ({Reason}).";
        }

        if (AccumulatedValue is decimal v && AccumulatedTarget is decimal t && ToCondition is not null)
        {
            return $"{HolderName}: {ToCondition} {v}/{t} ({Reason}).";
        }

        if (FromCondition is not null && ToCondition is not null)
        {
            return $"{HolderName}: {FromCondition} -> {ToCondition} ({Reason}).";
        }

        if (ToCondition is not null)
        {
            return $"{HolderName} gains {ToCondition} ({Reason}).";
        }

        if (FromCondition is not null)
        {
            return $"{HolderName} loses {FromCondition} ({Reason}).";
        }

        return $"{HolderName} ({Reason}).";
    }
}

/// <summary>Records an authored interaction verb rule firing.</summary>
public sealed record InteractionRuleFact(
    string RuleId,
    string Verb,
    string? SubjectName,
    string TargetName,
    string? Text = null) : PlayFact
{
    public override string Kind => "interaction.rule";

    public override string Describe() => Text is not null
        ? Text
        : SubjectName is null
            ? $"{Verb} {TargetName} [{RuleId}]."
            : $"{Verb} {SubjectName} on {TargetName} [{RuleId}].";
}
