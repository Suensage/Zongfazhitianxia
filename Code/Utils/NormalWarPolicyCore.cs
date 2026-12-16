using System;

namespace Chinese_Name.utils;

internal readonly struct NormalWarPolicyReading
{
    internal readonly int Tier;
    internal readonly float SelectionWeight;
    internal readonly int Available;
    internal readonly int Required;
    internal readonly bool Eligible;
    internal readonly int Reserve;
    internal readonly int Committed;

    internal NormalWarPolicyReading(int tier, float selectionWeight, int available, int required, bool eligible,
        int reserve, int committed)
    {
        Tier = tier;
        SelectionWeight = selectionWeight;
        Available = available;
        Required = required;
        Eligible = eligible;
        Reserve = reserve;
        Committed = committed;
    }
}

internal static class NormalWarPolicyCore
{
    internal const decimal ReserveRatio = 0.15m;
    internal const decimal SuperiorityRatio = 1.05m;
    internal const int StalledYears = 8;

    internal static int Tier(float warfare)
    {
        if (float.IsNaN(warfare) || float.IsInfinity(warfare)) return 0;
        int tier = 0;
        foreach (int threshold in constants.LineageRules.ABILITY_TIER_THRESHOLDS)
        {
            if (warfare < threshold) break;
            tier++;
        }
        return tier;
    }

    internal static float Weight(int tier) => 1.5f * (tier switch
    {
        1 => 1.15f,
        2 => 1.30f,
        3 => 1.45f,
        4 => 1.60f,
        5 => 1.75f,
        _ => 1f
    });

    internal static bool PreferTarget(bool borders, int required, float distance,
        bool otherBorders, int otherRequired, float otherDistance)
    {
        if (borders != otherBorders) return borders;
        if (required != otherRequired) return required < otherRequired;
        return distance < otherDistance;
    }

    internal static bool CanSeekPeace(bool targetConquered, bool newFront, int attackers, int defenders,
        int yearsWithoutCapture) =>
        targetConquered || newFront || attackers < defenders || yearsWithoutCapture >= StalledYears;

    internal static NormalWarPolicyReading Evaluate(int totalWarriors, int occupiedWarriors,
        int targetWarriors, int alliedWarriors, float warfare)
    {
        int total = Math.Max(0, totalWarriors);
        int occupied = Math.Max(0, Math.Min(total, occupiedWarriors));
        int target = Math.Max(0, targetWarriors);
        int allies = Math.Max(0, alliedWarriors);
        int reserve = (int)Math.Ceiling(total * ReserveRatio);
        int surplus = total - occupied - reserve;
        int available = Math.Max(0, surplus);
        decimal requiredForce = Math.Ceiling(((decimal)target + allies) * SuperiorityRatio);
        int required = (int)Math.Min(int.MaxValue, requiredForce);
        int tier = Tier(warfare);
        return new NormalWarPolicyReading(tier, Weight(tier), available, required,
            surplus >= 0 && available >= requiredForce, reserve, occupied);
    }
}
