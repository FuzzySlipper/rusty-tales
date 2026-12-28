using RustyTales.Kernel.Facts;

namespace RustyTales.Core.Domains.Systemic;

/// <summary>Records one stimulus delivery through the unified <c>DeliverStimulus</c> pipeline.</summary>
public sealed record StimulusDeliveredFact(
    string Stimulus,
    decimal RawAmount,
    decimal EffectiveAmount,
    string TargetPlace,
    string TargetName,
    string? SourcePlace = null,
    string? StimulusName = null,
    string? SourceName = null) : PlayFact
{
    public override string Kind => "stimulus.delivered";

    public override string Describe()
    {
        string stimulusLabel = SystemicFactFormatting.DisplayLabel(StimulusName, Stimulus);
        string? sourceLabel = SystemicFactFormatting.CleanSourceName(SourceName);
        return sourceLabel is null
            ? $"{TargetName} receives {EffectiveAmount} {stimulusLabel}."
            : $"{TargetName} receives {EffectiveAmount} {stimulusLabel} from {sourceLabel}.";
    }

    /// <summary>Diagnostic form preserving qualified stimulus IDs, raw place keys, and pre-modifier amounts.</summary>
    public string DescribeVerbose() => SourcePlace is null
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
    decimal? AccumulatedTarget = null,
    string? FromConditionName = null,
    string? ToConditionName = null,
    string? TransformedToName = null) : PlayFact
{
    public override string Kind => "condition.transition";

    public override string Describe()
    {
        if (TransformedTo is not null)
        {
            string targetLabel = SystemicFactFormatting.DisplayLabel(TransformedToName, TransformedTo);
            return $"{HolderName} transforms into {targetLabel}.";
        }

        if (AccumulatedValue is decimal v && AccumulatedTarget is decimal t && ToCondition is not null)
        {
            string toLabel = SystemicFactFormatting.DisplayLabel(ToConditionName, ToCondition);
            return $"{HolderName}: {toLabel} ({v}/{t}).";
        }

        if (FromCondition is not null && ToCondition is not null)
        {
            string fromLabel = SystemicFactFormatting.DisplayLabel(FromConditionName, FromCondition);
            string toLabel = SystemicFactFormatting.DisplayLabel(ToConditionName, ToCondition);
            return $"{HolderName}: {fromLabel} -> {toLabel}.";
        }

        if (ToCondition is not null)
        {
            string toLabel = SystemicFactFormatting.DisplayLabel(ToConditionName, ToCondition);
            return $"{HolderName} gains {toLabel}.";
        }

        if (FromCondition is not null)
        {
            string fromLabel = SystemicFactFormatting.DisplayLabel(FromConditionName, FromCondition);
            return $"{HolderName} loses {fromLabel}.";
        }

        if (Reason.StartsWith("removed:", StringComparison.Ordinal))
        {
            return $"{HolderName} is removed.";
        }

        return $"{HolderName}.";
    }

    /// <summary>Diagnostic form preserving qualified condition/transform IDs and internal transition reasons.</summary>
    public string DescribeVerbose()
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
            ? $"{Verb} {TargetName}."
            : $"{Verb} {SubjectName} on {TargetName}.";

    /// <summary>Diagnostic form preserving the internal interaction rule ID when no narration text is authored.</summary>
    public string DescribeVerbose() => Text is not null
        ? Text
        : SubjectName is null
            ? $"{Verb} {TargetName} [{RuleId}]."
            : $"{Verb} {SubjectName} on {TargetName} [{RuleId}].";
}

internal static class SystemicFactFormatting
{
    internal static string DisplayLabel(string? displayName, string rawId)
    {
        if (!string.IsNullOrWhiteSpace(displayName))
        {
            return displayName;
        }

        int colon = rawId.IndexOf(':');
        string local = colon >= 0 && colon + 1 < rawId.Length ? rawId[(colon + 1)..] : rawId;
        return local.Replace('_', ' ');
    }

    internal static string? CleanSourceName(string? name) =>
        string.IsNullOrWhiteSpace(name) || name.Contains(':') || name.Contains('@')
            ? null
            : name;
}
