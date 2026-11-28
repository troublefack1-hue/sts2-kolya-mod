using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Localization.DynamicVars;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace KolyaMod;

// «Слияние разных карт» у костра: итогом остаётся первая карта, но при розыгрыше она
// последовательно выполняет собственный эффект и эффект сохранённой второй карты. Поэтому
// «3 урона 3 раза» остаётся именно тремя атаками, а не превращается в одну атаку на 9.
// Цена = ценаА + ценаБ + 1; X-карты исключены. Зачарования объединяются через MultiEnchant.
public sealed class MergeRestSiteOption : RestSiteOption
{
    public const string Id = "KOLYA_MERGE";

    public override string OptionId => Id;

    public override IEnumerable<string> AssetPaths => System.Array.Empty<string>();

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
        Log.Info($"[kolya_mod] слияние разных: {first.Id} затем {second.Id}, цена {first.EnergyCost.Canonical}, зачарования: {string.Join(", ", MultiEnchant.All(first).Select(e => $"{e.Id.Entry} {e.Amount}"))}");
        return true;
    }
}

// Связь «основа → вторая карта» живёт и в боевых копиях, и в сохранении. Вторая карта
// удалена из колоды, но её модель сохраняется целиком как вложенный SerializableCard.
public static class MergedCards
{
    public const string SaveKey = "KolyaMerged";
    static readonly Dictionary<CardModel, CardModel?> Parts = new();
    static readonly Dictionary<CardModel, MegaCrit.Sts2.Core.Entities.Cards.CardPlay> PlayData = new();

    public static bool Is(CardModel card) => Parts.ContainsKey(card);
    public static CardModel? Second(CardModel card) => Parts.TryGetValue(card, out var second) ? second : null;

    public static void Mark(CardModel first, CardModel second)
    {
        // У обеих выбранных карт уже один и тот же владелец. Owner нельзя назначать
        // повторно: игра выбрасывает "Card ... already has an owner".
        Parts[first] = second;
    }

    // OnPlay и TargetType переопределяются картами, поэтому патчим реальные переопределения,
    // а не только базовый CardModel (его виртуальные вызовы обходят базовое тело).
    public static void PatchCardPlays(Harmony harmony)
    {
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly;
        foreach (var type in AccessTools.GetTypesFromAssembly(typeof(CardModel).Assembly))
        {
            if (!typeof(CardModel).IsAssignableFrom(type)) continue;
            var onPlay = type.GetMethod("OnPlay", flags);
            if (onPlay != null && !onPlay.IsAbstract)
                harmony.Patch(onPlay, prefix: new HarmonyMethod(typeof(MergedCards), nameof(CapturePlay)));
            var targetGetter = type.GetProperty("TargetType", flags)?.GetGetMethod(true);
            if (targetGetter != null && !targetGetter.IsAbstract)
                harmony.Patch(targetGetter, postfix: new HarmonyMethod(typeof(MergedCards), nameof(AfterTargetType)));
        }
    }

    static void AfterTargetType(CardModel __instance, ref TargetType __result)
    {
        var second = Second(__instance);
        // Если хотя бы одна часть требует выбора врага, итоговая карта тоже его запрашивает.
        // Эффекты на себя выбранную цель игнорируют, атакующая часть получает её в CardPlay.
        if (second?.TargetType == TargetType.AnyEnemy) __result = TargetType.AnyEnemy;
    }

    static void CapturePlay(CardModel __instance, MegaCrit.Sts2.Core.Entities.Cards.CardPlay cardPlay) =>
        PlayData[__instance] = cardPlay;

    [HarmonyPatch(typeof(CardModel), nameof(CardModel.OnPlayWrapper))]
    static class FinishPlay
    {
        static void Postfix(CardModel __instance, ref Task __result,
            MegaCrit.Sts2.Core.GameActions.Multiplayer.PlayerChoiceContext choiceContext)
        {
            var second = Second(__instance);
            if (second == null || !PlayData.Remove(__instance, out var firstPlayData)) return;
            // Сначала игра полностью завершает первую карту и убирает её в ResultPile.
            // Только затем выполняем дополнительный эффект, не блокируя визуальную очередь.
            __result = PlaySecond(__result, second, choiceContext, firstPlayData);
        }
    }

    static async Task PlaySecond(Task firstPlay, CardModel second,
        MegaCrit.Sts2.Core.GameActions.Multiplayer.PlayerChoiceContext choiceContext,
        MegaCrit.Sts2.Core.Entities.Cards.CardPlay firstPlayData)
    {
        await firstPlay;
        var secondPlay = new MegaCrit.Sts2.Core.Entities.Cards.CardPlay
        {
            Card = second,
            Player = firstPlayData.Player,
            // Цель нужна только второй карте с одиночным выбором врага. Для AllEnemies
            // (например, «Раскат грома») цель обязана быть null: иначе AttackCommand
            // не заполняет список целей и весь PlayCardAction падает с "No targets set".
            Target = second.TargetType == TargetType.AnyEnemy ? firstPlayData.Target : null,
            ResultPile = firstPlayData.ResultPile,
            Resources = firstPlayData.Resources,
            IsAutoPlay = firstPlayData.IsAutoPlay,
            PlayIndex = firstPlayData.PlayIndex,
            PlayCount = firstPlayData.PlayCount,
        };
        var onPlay = AccessTools.Method(second.GetType(), "OnPlay");
        await (Task)onPlay.Invoke(second, new object[] { choiceContext, secondPlay })!;
    }

    static void CloneParts(CardModel original, CardModel clone)
    {
        if (!Parts.TryGetValue(original, out var second)) return;
        if (second == null)
        {
            Parts[clone] = null; // обратная совместимость со старыми сейвами
            return;
        }
        // После загрузки вложенная карта ещё не привязана к владельцу. Обычный CreateClone
        // обращается к её Owner и роняет PopulateCombatState перед боем. Клонируем сразу
        // для владельца итоговой карты — так же игра создаёт обычные боевые копии.
        Parts[clone] = clone.Owner != null ? second.CreateCloneForPlayer(clone.Owner) : second.CreateClone();
    }

    // Объединяем уже полностью отформатированные строки. Патч Description здесь не подходит:
    // он возвращает LocString без DynamicVars, поэтому {Block} и {Damage} оставались сырым текстом.
    [HarmonyPatch(typeof(CardModel), nameof(CardModel.GetDescriptionForPile),
        typeof(PileType), typeof(Creature))]
    static class CombinedDescription
    {
        static void Postfix(CardModel __instance, ref string __result, PileType pileType, Creature target)
        {
            var second = Second(__instance);
            if (second != null) __result += "\n\n" + second.GetDescriptionForPile(pileType, target);
        }
    }

    [HarmonyPatch(typeof(CardModel), nameof(CardModel.GetDescriptionForUpgradePreview))]
    static class CombinedUpgradeDescription
    {
        static void Postfix(CardModel __instance, ref string __result)
        {
            var second = Second(__instance);
            if (second != null) __result += "\n\n" + second.GetDescriptionForUpgradePreview();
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

    // Экран подробного просмотра использует MutableClone, а не CreateClone.
    [HarmonyPatch(typeof(AbstractModel), nameof(AbstractModel.MutableClone))]
    static class InspectClone
    {
        static void Postfix(AbstractModel __instance, AbstractModel __result)
        {
            if (__instance is not CardModel first || __result is not CardModel clone) return;
            CloneParts(first, clone);
            // MutableClone копирует зачарование, но не повторяет его ModifyCard: у «Острой»
            // значок есть, а прибавка к BaseValue теряется. Копия для просмотра должна точно
            // повторять уже рассчитанные значения оригинала, без повторного наложения бонусов.
            foreach (var kv in clone.DynamicVars)
                if (first.DynamicVars.TryGetValue(kv.Key, out var source)) kv.Value.BaseValue = source.BaseValue;
        }
    }

    [HarmonyPatch(typeof(CardModel), nameof(CardModel.ToSerializable))]
    static class Save
    {
        static void Postfix(CardModel __instance, SerializableCard __result)
        {
            if (!Parts.TryGetValue(__instance, out var second)) return;
            __result.Props ??= new SavedProperties();
            __result.Props.strings ??= new List<SavedProperties.SavedProperty<string>>();
            // Строковое поле поддерживается и файловыми сейвами, и сетевой синхронизацией.
            // Игровой сериализатор сохраняет Id, уровни, зачарования и наши вложенные Props.
            string data = second == null ? "1" : System.Text.Json.JsonSerializer.Serialize(second.ToSerializable(),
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
                var second = CardModel.FromSerializable(embedded);
                Parts[__result] = second;
                return;
            }
            var data = save.Props?.strings?.FirstOrDefault(s => s.name == SaveKey).value;
            if (string.IsNullOrEmpty(data)) return;
            if (data == "1")
            {
                Parts[__result] = null;
                return;
            }
            SerializableCard? restored;
            try
            {
                restored = System.Text.Json.JsonSerializer.Deserialize<SerializableCard>(data,
                    MegaCrit.Sts2.Core.Saves.JsonSerializationUtility.Options);
            }
            catch (System.Exception e)
            {
                Log.Error($"[kolya_mod] не удалось восстановить вторую карту слияния: {e.Message}");
                Parts[__result] = null;
                return;
            }
            if (restored == null)
            {
                Parts[__result] = null;
                return;
            }
            var card = CardModel.FromSerializable(restored);
            Parts[__result] = card;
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
