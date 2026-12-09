using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace KolyaMod;

// «Слияние разных карт»: первая карта остаётся видимой оболочкой, а остальные оригинальные
// модели хранятся плоским списком и последовательно выполняют собственные эффекты.
// Цена = ценаА + ценаБ + 1; X-карты исключены. Зачарования объединяются через MultiEnchant.
public sealed class MergeRestSiteOption : RestSiteOption
{
    public const string Id = "KOLYA_MERGE";

    public override string OptionId => Id;

    public override IEnumerable<string> AssetPaths => Array.Empty<string>();

    public override LocString Description => new("rest_site_ui",
        "OPTION_" + Id + (IsEnabled ? ".description" : ".descriptionDisabled"));

    bool _used;

    public override bool IsEnabled => !_used && Owner.Deck.Cards.Count >= 2;

    public MergeRestSiteOption(Player owner) : base(owner) { }

    public override async Task<bool> OnSelect()
    {
        var first = (await CardSelectCmd.FromDeckGeneric(Owner,
            new CardSelectorPrefs(new LocString("rest_site_ui", "KOLYA_MERGE_PROMPT_1"), 1) { Cancelable = true },
            c => !c.EnergyCost.CostsX)).FirstOrDefault();
        if (first == null) return false;
        var second = (await CardSelectCmd.FromDeckGeneric(Owner,
            new CardSelectorPrefs(new LocString("rest_site_ui", "KOLYA_MERGE_PROMPT_2"), 1) { Cancelable = true },
            c => c != first && !c.EnergyCost.CostsX)).FirstOrDefault();
        if (second == null) return false;

        foreach (var e in MultiEnchant.All(second).ToList())
        {
            var copy = ModelDb.GetById<EnchantmentModel>(e.Id).ToMutable();
            if (copy.CanEnchant(first)) CardCmd.Enchant(copy, first, e.Amount);
        }

        int cost = first.EnergyCost.GetResolved() + second.EnergyCost.GetResolved() + 1;
        CustomCardCosts.Set(first, cost);

        await CardPileCmd.RemoveFromDeck(second);
        MergedCards.Mark(first, second);
        _used = true;
        Log.Info($"[kolya_mod] слияние разных: {first.Id}, дополнительных частей: {MergedCards.PartsOf(first).Count}, цена {first.EnergyCost.Canonical}");
        return true;
    }
}

public static class MergedCards
{
    public const string SaveKey = "KolyaMerged";
    static readonly Dictionary<CardModel, List<CardModel>> Parts = new();
    static readonly MethodInfo GeneratePlayCountMethod = AccessTools.Method(typeof(CardModel), "GeneratePlayCount");
    static readonly PropertyInfo CurrentTargetProperty = AccessTools.Property(typeof(CardModel), nameof(CardModel.CurrentTarget));
    static readonly PropertyInfo CurrentPlayIndexProperty = AccessTools.Property(typeof(CardModel), nameof(CardModel.CurrentPlayIndex));
    static readonly PropertyInfo NetIdProperty = AccessTools.Property(
        typeof(MegaCrit.Sts2.Core.Context.LocalContext), "NetId");

    public static bool Is(CardModel card) => Parts.ContainsKey(card);
    public static IReadOnlyList<CardModel> PartsOf(CardModel card) =>
        Parts.TryGetValue(card, out var parts) ? parts : Array.Empty<CardModel>();

    public static void Mark(CardModel first, CardModel second)
    {
        if (!Parts.TryGetValue(first, out var existing)) Parts[first] = existing = new List<CardModel>();
        existing.AddRange(DetachFlat(second));
    }

    // Возвращает саму карту и все её прежние дополнительные части одним плоским списком.
    // Связи внутри поглощаемой карты удаляются, чтобы сохранение не становилось вложенным.
    static List<CardModel> DetachFlat(CardModel root)
    {
        var result = new List<CardModel>();
        var visited = new HashSet<CardModel>(ReferenceEqualityComparer.Instance);
        AddFlat(root);
        return result;

        void AddFlat(CardModel card)
        {
            if (!visited.Add(card)) return;
            result.Add(card);
            if (!Parts.Remove(card, out var children)) return;
            foreach (var child in children) AddFlat(child);
        }
    }

    // TargetType переопределяется картами, поэтому патчим реальные переопределения.
    // Обычные карты выходят из postfix после одной проверки словаря.
    public static void PatchCardPlays(Harmony harmony)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public |
            BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        foreach (var type in AccessTools.GetTypesFromAssembly(typeof(CardModel).Assembly))
        {
            if (!typeof(CardModel).IsAssignableFrom(type)) continue;
            var targetGetter = type.GetProperty("TargetType", flags)?.GetGetMethod(true);
            if (targetGetter != null && !targetGetter.IsAbstract)
                harmony.Patch(targetGetter, postfix: new HarmonyMethod(typeof(MergedCards), nameof(AfterTargetType)));
        }
    }

    static void AfterTargetType(CardModel __instance, ref TargetType __result)
    {
        if (!Parts.TryGetValue(__instance, out var parts)) return;
        if (parts.Any(part => (part.TargetType == TargetType.AnyEnemy || part.TargetType == TargetType.RandomEnemy))) __result = TargetType.AnyEnemy;
    }

    [HarmonyPatch(typeof(CardModel), nameof(CardModel.OnPlayWrapper))]
    static class FinishPlay
    {
        static void Postfix(CardModel __instance, ref Task __result,
            PlayerChoiceContext choiceContext, Creature target, bool isAutoPlay, ResourceInfo resources)
        {
            if (!Parts.TryGetValue(__instance, out var parts) || parts.Count == 0) return;
            // Захватываем бой ДО завершения оболочки. Таланты покидают боевые стопки,
            // а обычные карты перемещаются в них с разным таймингом у хоста и клиента.
            var combat = __instance.CombatState ?? __instance.Owner?.Creature.CombatState;
            __result = PlayParts(__result, __instance, parts.ToList(), combat,
                choiceContext, target, isAutoPlay, resources);
        }
    }

    [HarmonyPatch(typeof(CardModel), nameof(CardModel.CombatState), MethodType.Getter)]
    static class HiddenPartCombatState
    {
        static void Postfix(CardModel __instance, ref ICombatState? __result)
        {
            if (__result != null) return;
            foreach (var kv in Parts)
            {
                if (!kv.Value.Contains(__instance)) continue;
                __result = kv.Key.CombatState ?? __instance.Owner?.Creature.CombatState;
                return;
            }
        }
    }

    static async Task PlayParts(Task firstPlay, CardModel shell, List<CardModel> parts,
        ICombatState? combat, PlayerChoiceContext choiceContext, Creature target,
        bool isAutoPlay, ResourceInfo resources)
    {
        await firstPlay;
        var owner = shell.Owner;
        if (combat == null || owner == null || CombatManager.Instance.IsOverOrEnding) return;

        // Дополнительные части остаются внутри того же PlayCardAction, но имеют отдельную
        // область эффекта, чтобы игра корректно ждала завершения их команд и визуальной очереди.
        var effectCombatId = CombatManager.Instance.BeginCardOrPotionEffect(owner);
        try
        {
            foreach (var part in parts)
            {
                if (CombatManager.Instance.IsOverOrEnding || owner.Creature.IsDead) break;
                await PlayPart(shell, part, combat, choiceContext, target, isAutoPlay, resources, effectCombatId);
            }
        }
        finally
        {
            await CombatManager.Instance.EndCardOrPotionEffect(effectCombatId, owner);
        }
    }

    static async Task PlayPart(CardModel shell, CardModel part, ICombatState combat,
        PlayerChoiceContext choiceContext, Creature target, bool isAutoPlay,
        ResourceInfo resources, CombatId? effectCombatId)
    {
        // RandomEnemy сам выбирает цели внутри команды; выбранная для оболочки цель нужна
        // только картам AnyEnemy. Состояние боя скрытая часть получает от оболочки патчем выше.
        var partTarget = part.TargetType == TargetType.AnyEnemy ? target : null;
        CurrentTargetProperty.SetValue(part, partTarget);
        int playCount = await (Task<int>)GeneratePlayCountMethod.Invoke(part,
            new object[] { combat, partTarget! })!;
        var resultPile = shell.Pile?.Type ?? PileType.Discard;
        Log.Info($"[kolya_mod] часть составной карты: {shell.Id} + {part.Id}; " +
            $"оболочка ур.{shell.CurrentUpgradeLevel}: {string.Join(", ", shell.DynamicVars.Select(kv => $"{kv.Key}={kv.Value.BaseValue}"))}; " +
            $"часть ур.{part.CurrentUpgradeLevel}: {string.Join(", ", part.DynamicVars.Select(kv => $"{kv.Key}={kv.Value.BaseValue}"))}; " +
            $"цель: {partTarget?.ToString() ?? "авто/нет"}, повторов розыгрыша: {playCount}");

        try
        {
            for (int i = 0; i < playCount; i++)
            {
                if (CombatManager.Instance.IsOverOrEnding || part.Owner.Creature.IsDead) break;
                CurrentPlayIndexProperty.SetValue(part, i);
                var cardPlay = new CardPlay
                {
                    Card = part,
                    Player = part.Owner,
                    Target = partTarget,
                    ResultPile = resultPile,
                    Resources = resources,
                    IsAutoPlay = isAutoPlay,
                    PlayIndex = i,
                    PlayCount = playCount,
                };

                await Hook.BeforeCardPlayed(combat, cardPlay);
                if (CombatManager.Instance.IsCurrentLiveCombat(effectCombatId))
                    CombatManager.Instance.History.CardPlayStarted(combat, cardPlay);

                // NetId оболочки уже участвует в текущем сетевом PlayCardAction и одинаков
                // у всех клиентов. Скрытая часть не регистрируется в стопках и своего NetId
                // может не иметь, поэтому ветка создаётся от сетевого идентификатора оболочки.
                var shellNetId = (ulong?)NetIdProperty.GetValue(shell);
                if (!shellNetId.HasValue) throw new InvalidOperationException(
                    $"У составной карты {shell.Id} отсутствует NetId во время розыгрыша.");
                var branch = new BranchingPlayerChoiceContext(shell, shellNetId.Value,
                    GameActionType.Combat, choiceContext);
                branch.PushModel(part);
                var onPlay = AccessTools.Method(part.GetType(), "OnPlay");
                var playTask = (Task)onPlay.Invoke(part, new object[] { branch, cardPlay })!;
                await branch.AssignTaskAndWaitForPauseOrCompletion(playTask);
                if (part.Owner.Creature.IsDead) break;
                part.InvokeExecutionFinished();

                if (part.Enchantment != null)
                {
                    await part.Enchantment.OnPlay(choiceContext, cardPlay);
                    if (part.Owner.Creature.IsDead) break;
                    part.Enchantment.InvokeExecutionFinished();
                }

                if (part.Affliction != null)
                {
                    var affliction = part.Affliction;
                    await affliction.OnPlay(choiceContext, partTarget);
                    if (part.Owner.Creature.IsDead) break;
                    affliction.InvokeExecutionFinished();
                }

                if (CombatManager.Instance.IsCurrentLiveCombat(effectCombatId))
                    CombatManager.Instance.History.CardPlayFinished(combat, cardPlay);
                if (CombatManager.Instance.IsInProgress)
                    await Hook.AfterCardPlayed(combat, choiceContext, cardPlay);
            }
        }
        finally
        {
            CurrentTargetProperty.SetValue(part, null);
            CurrentPlayIndexProperty.SetValue(part, 0);
        }
    }

    static void CloneParts(CardModel original, CardModel clone)
    {
        if (!Parts.TryGetValue(original, out var parts)) return;
        // После загрузки дополнительная модель не имеет собственного Owner. У промежуточного
        // MutableClone его тоже ещё может не быть, поэтому берём владельца исходной оболочки.
        var owner = clone.Owner ?? original.Owner;
        Parts[clone] = parts.Select(part =>
        {
            // CardScope дополнительной карты восстанавливается через Owner ещё ДО CreateClone:
            // сам штатный CreateClone обращается к CardScope и падает без него.
            if (part.Owner == null && owner != null) part.Owner = owner;
            return owner != null ? part.CreateCloneForPlayer(owner) : part.CreateClone();
        }).ToList();
    }

    // Объединяем уже полностью отформатированные строки оригинальных моделей.
    [HarmonyPatch(typeof(CardModel), nameof(CardModel.GetDescriptionForPile),
        typeof(PileType), typeof(Creature))]
    static class CombinedDescription
    {
        static void Postfix(CardModel __instance, ref string __result, PileType pileType, Creature target)
        {
            if (!Parts.TryGetValue(__instance, out var parts)) return;
            foreach (var part in parts) __result += "\n\n" + part.GetDescriptionForPile(pileType, target);
        }
    }

    [HarmonyPatch(typeof(CardModel), nameof(CardModel.GetDescriptionForUpgradePreview))]
    static class CombinedUpgradeDescription
    {
        static void Postfix(CardModel __instance, ref string __result)
        {
            if (!Parts.TryGetValue(__instance, out var parts)) return;
            foreach (var part in parts) __result += "\n\n" + part.GetDescriptionForUpgradePreview();
        }
    }

    [HarmonyPatch(typeof(CardModel), nameof(CardModel.CreateClone))]
    static class Clone
    {
        static void Postfix(CardModel __instance, CardModel __result) => CloneParts(__instance, __result);
    }

    [HarmonyPatch(typeof(CardModel), nameof(CardModel.CreateCloneForPlayer))]
    static class CloneForPlayer
    {
        static void Postfix(CardModel __instance, CardModel __result) => CloneParts(__instance, __result);
    }

    [HarmonyPatch(typeof(AbstractModel), nameof(AbstractModel.MutableClone))]
    static class InspectClone
    {
        static void Postfix(AbstractModel __instance, AbstractModel __result)
        {
            if (__instance is not CardModel first || __result is not CardModel clone) return;
            CloneParts(first, clone);
            foreach (var kv in clone.DynamicVars)
                if (first.DynamicVars.TryGetValue(kv.Key, out var source)) kv.Value.BaseValue = source.BaseValue;
        }
    }

    [HarmonyPatch(typeof(CardModel), nameof(CardModel.ToSerializable))]
    static class Save
    {
        static void Postfix(CardModel __instance, SerializableCard __result)
        {
            if (!Parts.TryGetValue(__instance, out var parts)) return;
            __result.Props ??= new SavedProperties();
            __result.Props.strings ??= new List<SavedProperties.SavedProperty<string>>();
            // Пустой список сохраняется как старый маркер "1" для обратной совместимости.
            string data = parts.Count == 0 ? "1" : System.Text.Json.JsonSerializer.Serialize(
                parts.Select(part => part.ToSerializable()).ToList(),
                MegaCrit.Sts2.Core.Saves.JsonSerializationUtility.Options);
            __result.Props.strings.Add(new SavedProperties.SavedProperty<string>(SaveKey, data));
        }
    }

    [HarmonyPatch(typeof(CardModel), nameof(CardModel.FromSerializable))]
    static class Load
    {
        static void Postfix(SerializableCard save, CardModel __result)
        {
            // Совместимость с короткоживущей версией, которая писала вложенный cards.
            var embedded = save.Props?.cards?.FirstOrDefault(s => s.name == SaveKey).value;
            if (embedded != null)
            {
                Parts[__result] = DetachFlat(CardModel.FromSerializable(embedded));
                return;
            }

            var data = save.Props?.strings?.FirstOrDefault(s => s.name == SaveKey).value;
            if (string.IsNullOrEmpty(data) || data == "1")
            {
                if (data == "1") Parts[__result] = new List<CardModel>();
                return;
            }

            try
            {
                var restored = data.TrimStart().StartsWith("[")
                    ? System.Text.Json.JsonSerializer.Deserialize<List<SerializableCard>>(data,
                        MegaCrit.Sts2.Core.Saves.JsonSerializationUtility.Options)
                    : new List<SerializableCard> { System.Text.Json.JsonSerializer.Deserialize<SerializableCard>(data,
                        MegaCrit.Sts2.Core.Saves.JsonSerializationUtility.Options)! };
                Parts[__result] = restored == null ? new List<CardModel>() : restored
                    .Where(card => card != null)
                    .SelectMany(card => DetachFlat(CardModel.FromSerializable(card)))
                    .ToList();
            }
            catch (Exception e)
            {
                // Повреждённые дополнительные данные не должны уничтожать основную карту.
                Log.Error($"[kolya_mod] не удалось восстановить части слияния: {e.Message}");
                Parts[__result] = new List<CardModel>();
            }
        }
    }
}

[HarmonyPatch(typeof(Hook), nameof(Hook.ModifyRestSiteOptions))]
public static class AddMergeOption
{
    static void Prefix(Player player, ICollection<RestSiteOption> options)
    {
        if (!options.OfType<MergeRestSiteOption>().Any()) options.Add(new MergeRestSiteOption(player));
    }
}

[HarmonyPatch(typeof(RestSiteOption), nameof(RestSiteOption.Icon), MethodType.Getter)]
public static class MergeIcon
{
    static Texture2D? _icon;

    static bool Prefix(RestSiteOption __instance, ref Texture2D __result)
    {
        if (__instance is not MergeRestSiteOption) return true;
        if (_icon == null)
        {
            var dir = Path.GetDirectoryName(typeof(MergeIcon).Assembly.Location)!;
            _icon = ImageTexture.CreateFromImage(Image.LoadFromFile(Path.Combine(dir, "option_merge.png")));
        }
        __result = _icon;
        return false;
    }
}
