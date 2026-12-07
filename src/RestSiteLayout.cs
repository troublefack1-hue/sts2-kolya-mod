using System.Linq;
using System.Runtime.CompilerServices;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Nodes.RestSite;
using MegaCrit.Sts2.Core.Nodes.Rooms;

namespace KolyaMod;

// Ванильные действия остаются в исходном ряду. Дополнительные действия мода
// переносятся в отдельный штатный HBoxContainer ниже, поэтому область нажатия
// совпадает с кнопками, а «Тренировка» и «Высиживание яйца» не ломают раскладку.
[HarmonyPatch(typeof(NRestSiteRoom), "UpdateRestSiteOptions")]
public static class RestSiteLayout
{
    const string RowName = "KolyaExtraOptions";
    const float DescriptionOffset = 180f;
    sealed class DescriptionState { public float OriginalY; }
    static readonly ConditionalWeakTable<NRestSiteRoom, DescriptionState> OriginalDescriptionY = new();

    static void MoveDescription(NRestSiteRoom room)
    {
        var field = AccessTools.Field(typeof(NRestSiteRoom), "_originalDescriptionYPos");
        var state = OriginalDescriptionY.GetOrCreateValue(room);
        if (state.OriginalY == 0) state.OriginalY = (float)field.GetValue(room)!;
        float moved = state.OriginalY + DescriptionOffset;
        field.SetValue(room, moved);
        if (AccessTools.PropertyGetter(typeof(NRestSiteRoom), "Description").Invoke(room, null) is Control description)
            description.Position = new Vector2(description.Position.X, moved);
    }

    static void Prefix(NRestSiteRoom __instance)
    {
        // Штатный Update удаляет только детей исходного контейнера. Возвращаем сюда
        // прошлые дополнительные кнопки ДО перестроения, иначе в нижнем ряду остаются
        // старые дубли с уже несуществующими Option, а IndexOf даёт -1 в кооперативе.
        var container = AccessTools.Field(typeof(NRestSiteRoom), "_choicesContainer").GetValue(__instance) as Control;
        var row = container?.GetParent().GetNodeOrNull<HBoxContainer>(RowName);
        if (row == null) return;
        foreach (var button in row.GetChildren().OfType<NRestSiteButton>().ToList())
            button.Reparent(container);
    }

    static void Postfix(NRestSiteRoom __instance)
    {
        var container = AccessTools.Field(typeof(NRestSiteRoom), "_choicesContainer").GetValue(__instance) as Control;
        if (container == null) return;
        var parent = container.GetParent();
        var row = parent.GetNodeOrNull<HBoxContainer>(RowName);
        if (row == null)
        {
            row = new HBoxContainer { Name = RowName, Alignment = BoxContainer.AlignmentMode.Center };
            row.AddThemeConstantOverride("separation", 24);
            parent.AddChild(row);
        }

        foreach (var button in container.GetChildren().OfType<NRestSiteButton>().ToList())
        {
            if (button.Option is CostDownRestSiteOption or FuseRestSiteOption or MergeRestSiteOption or TradeRestSiteOption)
                button.Reparent(row);
        }

        // Возвращаем кнопки при повторном построении списка, не дублируя их.
        foreach (var button in row.GetChildren().OfType<NRestSiteButton>().ToList())
        {
            if (button.Option is not (CostDownRestSiteOption or FuseRestSiteOption or MergeRestSiteOption or TradeRestSiteOption))
                button.Reparent(container);
        }

        row.Visible = row.GetChildCount() > 0;
        foreach (var button in row.GetChildren().OfType<NRestSiteButton>())
        {
            AccessTools.Field(typeof(NRestSiteButton), "_isUnclickable").SetValue(button, !button.Option.IsEnabled);
            button.MouseFilter = Control.MouseFilterEnum.Stop;
            button.FocusMode = Control.FocusModeEnum.All;
        }
        row.Position = container.Position + new Vector2(0, Mathf.Max(container.Size.Y, 105f) + 16f);
        MoveDescription(__instance);
    }

    // Игра анимирует описание к сохранённой исходной высоте; меняем и её тоже.
    [HarmonyPatch(typeof(NRestSiteRoom), "AnimateDescriptionUp")]
    public static class AnimateExtraDescription
    {
        static void Prefix(NRestSiteRoom __instance) => MoveDescription(__instance);
    }

    // EnableOptions/DisableOptions в игре обходят только старый контейнер. Используем
    // штатные Enable/Disable и не включаем уже истраченные действия повторно.
    [HarmonyPatch(typeof(NRestSiteRoom), "EnableOptions")]
    public static class EnableExtraOptions
    {
        static void Postfix(NRestSiteRoom __instance)
        {
            var container = AccessTools.Field(typeof(NRestSiteRoom), "_choicesContainer").GetValue(__instance) as Control;
            var row = container?.GetParent().GetNodeOrNull<HBoxContainer>(RowName);
            if (row == null) return;
            foreach (var button in row.GetChildren().OfType<NRestSiteButton>())
            {
                if (button.Option.IsEnabled) button.Enable();
                else button.Disable();
            }
        }
    }

    [HarmonyPatch(typeof(NRestSiteRoom), "DisableOptions")]
    public static class DisableExtraOptions
    {
        static void Postfix(NRestSiteRoom __instance)
        {
            var container = AccessTools.Field(typeof(NRestSiteRoom), "_choicesContainer").GetValue(__instance) as Control;
            var row = container?.GetParent().GetNodeOrNull<HBoxContainer>(RowName);
            if (row == null) return;
            foreach (var button in row.GetChildren().OfType<NRestSiteButton>()) button.Disable();
        }
    }
}
