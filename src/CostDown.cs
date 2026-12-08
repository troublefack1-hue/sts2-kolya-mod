using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.CommonUi;

namespace KolyaMod;

// «Снизить стоимость» у костра: снизить цену карты на 1, но НЕ ниже 1.
// Здоровье за услугу не списывается. Одна карта за отдых. Карты со стоимостью X
// и дешевле 2 не подходят — в окне выбора просто не показываются.
public sealed class CostDownRestSiteOption : RestSiteOption
{
    public const string Id = "KOLYA_COSTDOWN";

    public override string OptionId => Id;

    public override IEnumerable<string> AssetPaths => System.Array.Empty<string>();

    public override LocString Description => new("rest_site_ui",
        "OPTION_" + Id + (IsEnabled ? ".description" : ".descriptionDisabled"));

    // GetResolved учитывает кастомную базовую цену слитой карты. Canonical у старых
    // слитых карт мог остаться равным цене первой половины и не пропускал их в список.
    static bool Fits(CardModel c) => !c.EnergyCost.CostsX && c.EnergyCost.GetResolved() >= 2;

    public override bool IsEnabled => Owner.Deck.Cards.Any(Fits);

    public CostDownRestSiteOption(Player owner) : base(owner) { }

    public override async Task<bool> OnSelect()
    {
        var deck = Owner.Deck.Cards;
        // Не открываем пустой сетевой выбор: игра иначе автоматически завершает костёр.
        if (!deck.Any(Fits)) return false;
        var card = (await CardSelectCmd.FromDeckGeneric(Owner,
            new CardSelectorPrefs(new LocString("rest_site_ui", "KOLYA_COSTDOWN_PROMPT"), 1) { Cancelable = true },
            Fits)).FirstOrDefault();
        if (card == null) return false;

        int cost = card.EnergyCost.GetResolved() - 1; // не ниже 1: Fits пропускает только карты от 2
        CustomCardCosts.Set(card, cost);
        Log.Info($"[kolya_mod] снижение стоимости: {card.Id} → {cost}, здоровье не списано ({Owner.Creature.CurrentHp})");
        return true;
    }
}

[HarmonyPatch(typeof(Hook), nameof(Hook.ModifyRestSiteOptions))]
public static class AddCostDownOption
{
    static void Prefix(Player player, ICollection<RestSiteOption> options)
    {
        if (options.OfType<CostDownRestSiteOption>().Any()) return;
        var option = new CostDownRestSiteOption(player);
        options.Add(option);
        var costs = string.Join(", ", player.Deck.Cards.GroupBy(c => c.Id.Entry)
            .Select(g => $"{g.Key}={g.First().EnergyCost.GetResolved()}"));
        Log.Info($"[kolya_mod] костёр: снижение стоимости доступно={option.IsEnabled} для {player.NetId}; цены: {costs}");
    }
}

[HarmonyPatch(typeof(RestSiteOption), nameof(RestSiteOption.Icon), MethodType.Getter)]
public static class CostDownIcon
{
    static Texture2D? _icon;

    static bool Prefix(RestSiteOption __instance, ref Texture2D __result)
    {
        if (__instance is not CostDownRestSiteOption) return true;
        if (_icon == null)
        {
            var dir = Path.GetDirectoryName(typeof(CostDownIcon).Assembly.Location)!;
            _icon = ImageTexture.CreateFromImage(Image.LoadFromFile(Path.Combine(dir, "option_costdown.png")));
        }
        __result = _icon;
        return false;
    }
}
