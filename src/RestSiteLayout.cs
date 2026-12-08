using System;
using System.Linq;
using System.Text.RegularExpressions;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Nodes.RestSite;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.addons.mega_text;

namespace KolyaMod;

// Единый список у левого края: оба персонажа и костёр остаются видимыми.
// Все строки — настоящие NRestSiteButton с исходными Option и сетевыми индексами.
// Меняется только их визуальное представление и контейнер с прокруткой.
[HarmonyPatch(typeof(NRestSiteRoom), "UpdateRestSiteOptions")]
public static class RestSiteLayout
{
    const string RootName = "KolyaRestList";
    const string ScrollName = "Scroll";
    const string ListName = "List";
    const string LegacyRowName = "KolyaExtraOptions";
    const float RowHeight = 92f;

    static Control Choices(NRestSiteRoom room) =>
        AccessTools.Field(typeof(NRestSiteRoom), "_choicesContainer").GetValue(room) as Control
        ?? throw new InvalidOperationException("Контейнер действий костра не найден.");

    static VBoxContainer? ListOf(Control root) =>
        root.GetNodeOrNull<VBoxContainer>($"{ScrollName}/{ListName}");

    static StyleBoxFlat Style(Color background, Color border, int width = 1)
    {
        return new StyleBoxFlat
        {
            BgColor = background,
            BorderColor = border,
            BorderWidthLeft = width,
            BorderWidthTop = width,
            BorderWidthRight = width,
            BorderWidthBottom = width,
            CornerRadiusTopLeft = 12,
            CornerRadiusTopRight = 12,
            CornerRadiusBottomLeft = 12,
            CornerRadiusBottomRight = 12,
        };
    }

    static Label MakeLabel(string name, string text, int fontSize, Color color, Vector2 position, Vector2 size)
    {
        return new Label
        {
            Name = name,
            Text = text,
            Position = position,
            Size = size,
            ClipText = true,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            VerticalAlignment = VerticalAlignment.Center,
        }.WithFontSize(fontSize).WithFontColor(color);
    }

    static T WithFontSize<T>(this T label, int size) where T : Label
    {
        label.AddThemeFontSizeOverride("font_size", size);
        return label;
    }

    static T WithFontColor<T>(this T label, Color color) where T : Label
    {
        label.AddThemeColorOverride("font_color", color);
        return label;
    }

    static string Subtitle(RestSiteOption option)
    {
        string text = option switch
        {
            CostDownRestSiteOption => "−1 к цене карты",
            FuseRestSiteOption => "Объединить одинаковые карты",
            MergeRestSiteOption => "Собственные эффекты каждой части",
            TradeRestSiteOption => "Предложить карту напарнику",
            _ => option.Description.GetFormattedText(),
        };
        // Обычный Godot.Label показывает BBCode буквально. Полное описание остаётся
        // форматированным в MegaRichTextLabel, а краткая подпись должна быть чистым текстом.
        return Regex.Replace(text, @"\[[^\]]*\]", string.Empty);
    }

    static void BuildRow(NRestSiteButton button, float width)
    {
        button.CustomMinimumSize = new Vector2(width, RowHeight);
        button.Size = new Vector2(width, RowHeight);
        button.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        button.MouseFilter = Control.MouseFilterEnum.Stop;
        button.FocusMode = Control.FocusModeEnum.All;

        // Старые изображение и подпись оставляем на месте для Reload/OnFocus игры,
        // но не показываем: поверх них единая компактная строка.
        if (AccessTools.Field(typeof(NRestSiteButton), "_visuals").GetValue(button) is Control visuals)
            visuals.Visible = false;
        if (AccessTools.Field(typeof(NRestSiteButton), "_label").GetValue(button) is MegaLabel label)
            label.Visible = false;
        if (AccessTools.Field(typeof(NRestSiteButton), "_icon").GetValue(button) is TextureRect originalIcon)
            originalIcon.Visible = false;
        if (AccessTools.Field(typeof(NRestSiteButton), "_outline").GetValue(button) is Control originalOutline)
            originalOutline.Visible = false;
        if (button.GetNodeOrNull<Panel>("KolyaRow") != null) return;

        var panel = new Panel
        {
            Name = "KolyaRow",
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        panel.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        button.AddChild(panel);

        var iconFrame = new Panel
        {
            Name = "KolyaIconFrame",
            Position = new Vector2(10, 8),
            Size = new Vector2(66, 66),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        iconFrame.AddThemeStyleboxOverride("panel", Style(new Color("101a20"), new Color("76684a")));
        panel.AddChild(iconFrame);

        var icon = new TextureRect
        {
            Name = "KolyaIcon",
            Texture = button.Option.Icon,
            Position = new Vector2(4, 4),
            Size = new Vector2(58, 58),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        // При смене ExpandMode Godot сохраняет прежний размер текстуры. Задаём его
        // ещё раз ПОСЛЕ IgnoreSize, иначе иконка остаётся 256×256 и закрывает текст.
        iconFrame.AddChild(icon);
        icon.Size = new Vector2(58, 58);

        panel.AddChild(MakeLabel("KolyaTitle", button.Option.Title.GetFormattedText(), 20,
            new Color("ece9df"), new Vector2(88, 8), new Vector2(width - 100, 29)));
        var subtitle = MakeLabel("KolyaSubtitle", Subtitle(button.Option), 14,
            new Color("aebbb7"), new Vector2(88, 39), new Vector2(width - 100, 43));
        subtitle.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        subtitle.MaxLinesVisible = 2;
        subtitle.ClipText = false;
        subtitle.ClipContents = true;
        panel.AddChild(subtitle);
        RefreshRow(button, false);
    }

    internal static void RefreshRow(NRestSiteButton button, bool focused)
    {
        if (button.GetNodeOrNull<Panel>("KolyaRow") is not { } panel) return;
        bool enabled = button.Option.IsEnabled;
        var bg = focused && enabled ? new Color("403523") : new Color("1d2b31");
        var border = focused && enabled ? new Color("e8b75b") : new Color("4b5c60");
        panel.AddThemeStyleboxOverride("panel", Style(bg, border, focused && enabled ? 2 : 1));
        panel.SelfModulate = enabled ? Colors.White : new Color(1, 1, 1, 0.43f);
        if (panel.GetNodeOrNull<Label>("KolyaTitle") is { } title)
            title.AddThemeColorOverride("font_color", focused && enabled ? new Color("ffe8b3") : new Color("ece9df"));
    }

    static void BuildRoot(NRestSiteRoom room, Control choices)
    {
        if (room.GetNodeOrNull<Panel>(RootName) != null) return;
        var root = new Panel
        {
            Name = RootName,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        root.AddThemeStyleboxOverride("panel", Style(new Color(0.055f, 0.09f, 0.11f, 0.94f), new Color("6a5b3d")));
        room.AddChild(root);

        root.AddChild(MakeLabel("Header", "ДЕЙСТВИЯ У КОСТРА", 18,
            new Color("cebb92"), new Vector2(20, 12), new Vector2(330, 34)));
        root.AddChild(MakeLabel("Count", "", 15,
            new Color("90a098"), new Vector2(330, 15), new Vector2(140, 28)));

        var scroll = new ScrollContainer
        {
            Name = ScrollName,
            FollowFocus = true,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            MouseFilter = Control.MouseFilterEnum.Stop,
        };
        root.AddChild(scroll);
        var list = new VBoxContainer
        {
            Name = ListName,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        list.AddThemeConstantOverride("separation", 8);
        scroll.AddChild(list);

        var bar = scroll.GetVScrollBar();
        bar.CustomMinimumSize = new Vector2(12, 0);
        bar.AddThemeStyleboxOverride("scroll", Style(new Color("26363a"), new Color("26363a"), 0));
        bar.AddThemeStyleboxOverride("grabber", Style(new Color("a98b53"), new Color("d0ae68"), 1));
        bar.AddThemeStyleboxOverride("grabber_highlight", Style(new Color("c3a263"), new Color("efd083"), 1));
        bar.AddThemeStyleboxOverride("grabber_pressed", Style(new Color("e8b75b"), new Color("ffe0a0"), 1));

        // Штатное описание продолжает получать текст от NRestSiteButton.RefreshTextState.
        if (AccessTools.PropertyGetter(typeof(NRestSiteRoom), "Description").Invoke(room, null) is MegaRichTextLabel description)
            description.Reparent(root);
    }

    static void LayoutRoot(NRestSiteRoom room, int optionCount)
    {
        var root = room.GetNodeOrNull<Panel>(RootName);
        if (root == null) return;
        var viewport = room.GetViewportRect().Size;
        float width = Mathf.Clamp(viewport.X * 0.275f, 400f, 530f);
        float height = viewport.Y - 244f;
        root.Position = new Vector2(24, 220);
        root.Size = new Vector2(width, height);
        if (root.GetNodeOrNull<Label>("Count") is { } count)
        {
            count.Position = new Vector2(width - 172, 15);
            count.Text = optionCount > 6 ? $"1–{Math.Min(6, optionCount)} из {optionCount}" : $"{optionCount}";
        }
        if (root.GetNodeOrNull<Label>("Header") is { } header)
            header.Size = new Vector2(width - 192, 34);

        var scroll = root.GetNodeOrNull<ScrollContainer>(ScrollName)!;
        scroll.Position = new Vector2(16, 58);
        scroll.Size = new Vector2(width - 32, height - 282);
        if (ListOf(root) is { } list)
            list.CustomMinimumSize = new Vector2(scroll.Size.X - 18, 0);

        if (root.GetNodeOrNull<MegaRichTextLabel>("Description") is { } description)
        {
            description.Position = new Vector2(20, height - 212);
            description.Size = new Vector2(width - 40, 190);
            description.AutoSizeEnabled = true;
            description.MinFontSize = 14;
            description.MaxFontSize = 18;
            description.FitContent = false;
            description.ScrollActive = true;
            description.ScrollFollowing = false;
            description.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            description.ClipContents = true;
            description.MouseFilter = Control.MouseFilterEnum.Stop;
            AccessTools.Field(typeof(NRestSiteRoom), "_originalDescriptionYPos")
                .SetValue(room, description.Position.Y);
        }
    }

    static void Prefix(NRestSiteRoom __instance)
    {
        var choices = Choices(__instance);
        // UpdateRestSiteOptions удаляет только детей исходного контейнера. Возвращаем
        // реальные кнопки ДО очистки, чтобы ни одна старая Option не осталась в списке.
        if (__instance.GetNodeOrNull<Panel>(RootName) is { } root && ListOf(root) is { } list)
            foreach (var button in list.GetChildren().OfType<NRestSiteButton>().ToList())
                button.Reparent(choices);

        // Убираем контейнер прежней двухрядной версии при обновлении старой сцены.
        var legacy = choices.GetParent().GetNodeOrNull<HBoxContainer>(LegacyRowName);
        if (legacy != null)
        {
            foreach (var button in legacy.GetChildren().OfType<NRestSiteButton>().ToList())
                button.Reparent(choices);
            legacy.QueueFree();
        }
    }

    static void Postfix(NRestSiteRoom __instance)
    {
        var choices = Choices(__instance);
        BuildRoot(__instance, choices);
        var root = __instance.GetNodeOrNull<Panel>(RootName)!;
        var scroll = root.GetNodeOrNull<ScrollContainer>(ScrollName)!;
        var list = ListOf(root)!;
        var buttons = choices.GetChildren().OfType<NRestSiteButton>().ToList();
        LayoutRoot(__instance, buttons.Count);
        float rowWidth = Mathf.Max(320f, scroll.Size.X - 20f);

        for (int i = 0; i < buttons.Count; i++)
        {
            var button = buttons[i];
            button.Reparent(list);
            BuildRow(button, rowWidth);
            if (button.Option.IsEnabled) button.Enable();
            else button.Disable();
            RefreshRow(button, false);
            // Колесо мыши прокручивает список даже над настоящей кнопкой.
            button.GuiInput += input =>
            {
                if (input is not InputEventMouseButton { Pressed: true } mouse) return;
                if (mouse.ButtonIndex is not (MouseButton.WheelUp or MouseButton.WheelDown)) return;
                scroll.ScrollVertical += (int)(mouse.ButtonIndex == MouseButton.WheelUp ? -RowHeight : RowHeight);
                list.AcceptEvent();
            };
        }

        // NodePath фокуса меняется после Reparent, восстанавливаем клавиатурную навигацию.
        for (int i = 0; i < buttons.Count; i++)
        {
            var previous = buttons[(i - 1 + buttons.Count) % buttons.Count].GetPath();
            var next = buttons[(i + 1) % buttons.Count].GetPath();
            buttons[i].FocusNeighborTop = previous;
            buttons[i].FocusNeighborLeft = previous;
            buttons[i].FocusNeighborBottom = next;
            buttons[i].FocusNeighborRight = next;
        }

        choices.Visible = false;
        LayoutRoot(__instance, buttons.Count);
    }

    [HarmonyPatch(typeof(NRestSiteRoom), "GetButtonForOption")]
    public static class FindExtraOptionButton
    {
        static void Postfix(NRestSiteRoom __instance, RestSiteOption option, ref NRestSiteButton __result)
        {
            if (__result != null) return;
            if (__instance.GetNodeOrNull<Panel>(RootName) is not { } root || ListOf(root) is not { } list) return;
            __result = list.GetChildren().OfType<NRestSiteButton>()
                .FirstOrDefault(button => button.Option == option)!;
        }
    }

    [HarmonyPatch(typeof(NRestSiteRoom), "EnableOptions")]
    public static class EnableExtraOptions
    {
        static void Postfix(NRestSiteRoom __instance)
        {
            if (__instance.GetNodeOrNull<Panel>(RootName) is not { } root || ListOf(root) is not { } list) return;
            foreach (var button in list.GetChildren().OfType<NRestSiteButton>())
            {
                if (button.Option.IsEnabled) button.Enable();
                else button.Disable();
                RefreshRow(button, false);
            }
        }
    }

    [HarmonyPatch(typeof(NRestSiteRoom), "DisableOptions")]
    public static class DisableExtraOptions
    {
        static void Postfix(NRestSiteRoom __instance)
        {
            if (__instance.GetNodeOrNull<Panel>(RootName) is not { } root || ListOf(root) is not { } list) return;
            foreach (var button in list.GetChildren().OfType<NRestSiteButton>())
            {
                button.Disable();
                RefreshRow(button, false);
            }
        }
    }
}

[HarmonyPatch(typeof(NRestSiteButton), "OnFocus")]
public static class RestListButtonFocused
{
    static void Postfix(NRestSiteButton __instance) => RestSiteLayout.RefreshRow(__instance, true);
}

[HarmonyPatch(typeof(NRestSiteButton), "OnUnfocus")]
public static class RestListButtonUnfocused
{
    static void Postfix(NRestSiteButton __instance) => RestSiteLayout.RefreshRow(__instance, false);
}
