using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Singleton;
using MegaCrit.Sts2.Core.Runs;

namespace KolyaMod;

// Акты 1–6 сохраняют прежний плавный рост. Акты 7–10 — отдельная «адская» фаза:
// HP: ×2,75 / ×4 / ×5,75 / ×8; урон: ×2,25 / ×3 / ×3,75 / ×5.
// HP растёт быстрее урона, чтобы поздние бои были напряжёнными, а не заканчивались мгновенной смертью.
public static class EnemyScaling
{
    public const decimal Top = 4m;
    static readonly decimal[] LateHp = { 2.75m, 4m, 5.75m, 8m };
    static readonly decimal[] LateDamage = { 2.25m, 3m, 3.75m, 5m };

    public static decimal Multiplier(int actIndex) =>
        1m + (Top - 1m) * Square(System.Math.Clamp(actIndex - 2, 0, MoreActs.TotalActs - 3) / (decimal)(MoreActs.TotalActs - 3));

    public static decimal HpMultiplier(int actIndex) => actIndex >= 6 && actIndex <= 9
        ? LateHp[actIndex - 6]
        : Multiplier(actIndex);

    public static decimal DamageMultiplier(int actIndex) => actIndex >= 6 && actIndex <= 9
        ? LateDamage[actIndex - 6]
        : Multiplier(actIndex);

    // показатель 1,5: между ровным ростом и квадратом — начало не скучное, конец круче
    static decimal Square(decimal x) => (decimal)System.Math.Pow((double)x, 1.5);
}

[HarmonyPatch(typeof(Creature), nameof(Creature.ScaleMonsterHpForMultiplayer))]
public static class EnemyHpScaling
{
    static void Postfix(Creature __instance, int actIndex)
    {
        var mult = EnemyScaling.HpMultiplier(actIndex);
        if (mult == 1m) return;
        __instance.SetMaxHpInternal(decimal.Round(__instance.MaxHp * mult));
        __instance.SetCurrentHpInternal(__instance.MaxHp);
    }
}

[HarmonyPatch(typeof(Hook), nameof(Hook.ModifyDamage))]
public static class EnemyDamageScaling
{
    static void Postfix(ref decimal __result, IRunState runState, Creature? dealer)
    {
        if (dealer == null || !dealer.IsMonster) return;
        __result = decimal.Floor(__result * EnemyScaling.DamageMultiplier(runState.CurrentActIndex));
    }
}

// Кооператив: ванильная таблица масштабирования под число игроков знает только 3 акта
// и бросает ArgumentOutOfRangeException на 4-м. Для актов 4+ берём строку последнего
// ванильного акта; наш множитель (EnemyHpScaling/EnemyDamageScaling) применяется поверх.
[HarmonyPatch(typeof(MultiplayerScalingModel), nameof(MultiplayerScalingModel.GetMultiplayerScaling))]
public static class MultiplayerScalingActClamp
{
    static void Prefix(ref int actIndex) =>
        actIndex = System.Math.Clamp(actIndex, 0, ModelDb.ActsByIndex.Count - 1);
}
