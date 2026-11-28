using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Hooks;

namespace KolyaMod;

// Между ходами игрок сохраняет половину блока (округление вниз), а не весь запас.
// Враги теряют блок по-прежнему. Вызов ванильного LoseBlockInternal синхронен и не создаёт
// отдельное сетевое действие: это непосредственная замена ванильного ClearBlock для игрока.
[HarmonyPatch(typeof(Creature), "ClearBlock")]
public static class KeepBlock
{
    static readonly MethodInfo LoseBlockInternal = AccessTools.Method(typeof(Creature), "LoseBlockInternal");

    static bool Prefix(Creature __instance)
    {
        if (!__instance.IsPlayer) return true;
        decimal retained = decimal.Floor(__instance.Block / 2m);
        decimal lost = __instance.Block - retained;
        if (lost > 0m) LoseBlockInternal.Invoke(__instance, new object[] { lost });
        return false;
    }
}

// С вечным блоком «Баррикада» и «Размытие» бесполезны — убираем их из наград и магазина.
[HarmonyPatch(typeof(CardPoolModel), nameof(CardPoolModel.GetUnlockedCards))]
public static class RemoveBlockKeepers
{
    static IEnumerable<CardModel> Postfix(IEnumerable<CardModel> __result) =>
        __result.Where(c => c is not Barricade and not Blur);
}
