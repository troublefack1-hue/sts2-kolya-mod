using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Powers;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace KolyaMod;

// Мутации врагов с 1-го акта (docs/mutations.md). Обычные враги и элита: 1 мутация на актах 1–3,
// 2 на 4–6, 3 на 7–9, 4 на 10-м. Боссы мутируют с 4-го акта: 1, с 7-го — 2, на 10-м — 3.
// Пул — тактические силы: они меняют способ победы (не тянуть бой, бить большими ударами,
// лечить/снимать), а не просто добавляют урон. Сила мутаций растёт с актом.
[HarmonyPatch(typeof(Hook), nameof(Hook.BeforeCombatStart))]
public static class Mutations
{
    // кого именно мутировали в этом бою — для награды; заполняется детерминированно,
    // в совместной игре у всех клиентов одинаково
    static readonly HashSet<Creature> MutatedEnemies = new();
    static ICombatState? _combat;
    public static bool IsMutated(Creature c) => MutatedEnemies.Contains(c);

    // a — индекс акта (0-based); суммы растут с актом
    // Система семейств: мутации делятся на 4 семейства, на одного врага — не больше одной
    // мутации из семейства. Враг с 4 мутациями (10-й акт) гарантированно получает по одной
    // из каждого семейства — разнообразие и контр-игра вместо стака однотипных капов.
    enum Fam { Оборона, Контроль, Атака, Заражение }

    static readonly (string Name, Fam Family, Func<Creature, int, Task> Apply)[] All =
    {
        ("Прочный панцирь", Fam.Оборона,  (c, a) => Give<HardenedShellPower>(c, 20)),
        ("Живучесть",       Fam.Оборона,  (c, a) => Give<HardToKillPower>(c, 9)),
        ("Шипы",            Fam.Оборона,  (c, a) => Give<ThornsPower>(c, 5 + a)),
        ("Баррикада",       Fam.Оборона,  (c, a) => Give<BarricadePower>(c, 1)),
        ("Изворотливость",  Fam.Контроль, (c, a) => Give<SlipperyPower>(c, 1)),
        ("Немезис",         Fam.Контроль, (c, a) => Give<NemesisPower>(c, 1)),
        ("Артефакт",        Fam.Контроль, (c, a) => Give<ArtifactPower>(c, 1 + a / 6)),
        ("Бешенство",       Fam.Атака,    (c, a) => Give<EnragePower>(c, 2 + a / 3)),
        ("Ритуал",          Fam.Атака,    (c, a) => Give<RitualPower>(c, 2 + a / 4)),
        ("Отравитель",      Fam.Заражение,(c, a) => { Poisoner.Mark(c); return Task.CompletedTask; }),
        ("Регенерация",     Fam.Заражение,(c, a) => Give<RegenPower>(c, 6 + a)),
        // 0.3.20: принципиально новые приёмы — ответ на «сидят в броне» (NewTactics.cs)
        ("Гниение",         Fam.Заражение,(c, a) => { NewTactics.MarkCorrode(c); return Task.CompletedTask; }),
        ("Порча",           Fam.Контроль, (c, a) => HexPlayers(c)),
        ("Подавление",      Fam.Атака,    (c, a) => CrushPlayers(c, 1 + a / 4)),
        // 0.3.30: призыватель (Summoner.cs) — враг зовёт себе подмогу того же вида
        ("Призыватель",     Fam.Атака,    (c, a) => { Summoner.Mark(c); return Task.CompletedTask; }),
    };

    // «Порча»: ванильный Hex на каждого игрока — карты в руке прокляты (afflict)
    static async Task HexPlayers(Creature source)
    {
        var players = source.CombatState?.Players;
        if (players == null) return;
        foreach (var p in players)
        {
            await PowerCmd.Apply<HexPower>(new ThrowingPlayerChoiceContext(), p.Creature, 1, source, null);
            Log.Info($"[kolya_mod] порча: игрок {p.NetId} проклят ({source.Monster?.Id})");
        }
    }

    // «Подавление»: ванильные Слабость и Уязвимость на каждого игрока — бьёт по «сиди в броне»:
    // атаки слабее, а получаемый урон выше, блок не спасает
    static async Task CrushPlayers(Creature source, long amount)
    {
        var players = source.CombatState?.Players;
        if (players == null) return;
        foreach (var p in players)
        {
            await PowerCmd.Apply<WeakPower>(new ThrowingPlayerChoiceContext(), p.Creature, amount, source, null);
            await PowerCmd.Apply<VulnerablePower>(new ThrowingPlayerChoiceContext(), p.Creature, amount, source, null);
            Log.Info($"[kolya_mod] подавление: игрок {p.NetId} ослаблен ({source.Monster?.Id})");
        }
    }

    static Task Give<T>(Creature c, decimal amount) where T : PowerModel =>
        PowerCmd.Apply<T>(new ThrowingPlayerChoiceContext(), c, amount, c, null);

    public static int CountFor(int actIndex, RoomType room)
    {
        // Адская фаза: с 7-го акта обычные враги и элита получают 4 мутации, на 10-м — 5.
        // Боссы: 3 мутации с 7-го акта и 4 на 10-м; до 4-го акта боссы не мутируют.
        if (room == RoomType.Boss)
            return actIndex < 3 ? 0 : actIndex < 6 ? 1 : actIndex < 9 ? 3 : 4;
        return actIndex < 3 ? 1 : actIndex < 6 ? 2 : 4 + (actIndex >= 9 ? 1 : 0);
    }

    static void Postfix(IRunState runState, ICombatState? combatState, ref Task __result)
    {
        if (combatState?.Encounter == null) return;
        __result = Mutate(__result, runState, combatState);
    }

    static async Task Mutate(Task before, IRunState runState, ICombatState combat)
    {
        await before;
        int act = runState.CurrentActIndex;
        int count = CountFor(act, combat.Encounter!.RoomType);
        // хук BeforeCombatStart вызывается по разу на каждого игрока в коопе — чистим список
        // только при смене боя, а уже мутированных врагов пропускаем (иначе мутации
        // накладывались бы по кругу, по 2×/3× в зависимости от числа игроков)
        if (!ReferenceEquals(_combat, combat))
        {
            _combat = combat;
            MutatedEnemies.Clear();
        }
        if (count == 0) return;
        // игровой генератор забега: у всех игроков совместной игры мутации совпадут
        var rng = runState.Rng.Niche;
        bool bossFight = combat.Encounter.RoomType == RoomType.Boss;
        // элитки актов 1+ и боссы актов 4+: вместо первой статовой — поведенческая мутация
        // (docs/mutation_library.md): элитки — ярус I (акты 1–2), II (3–5), III (6+);
        // боссы — уникальная мутация из босс-пула. Сид и координаты общие с подсказкой на карте.
        bool isElite = combat.Encounter.RoomType == RoomType.Elite;
        bool behaviorFirst = isElite || bossFight && act >= 3;
        foreach (var enemy in combat.Enemies.ToList())
        {
            if (MutatedEnemies.Contains(enemy)) continue;
            // Случайный выбор без возврата: одно семейство — одна мутация на врага.
            // Уникальные боссы не клонируются: их AI и фазы не рассчитаны на вторую
            // сущность того же типа, поэтому копия может просто не участвовать в ходах.
            var pool = All.ToList();
            if (bossFight) pool = pool.Where(p => p.Name != "Призыватель").ToList();
            var taken = new HashSet<Fam>();
            for (int i = 0; i < count && pool.Count > 0; i++)
            {
                if (behaviorFirst && i == 0)
                {
                    // мутация комнаты выбирается хэшем (сид забега, координаты точки) — та же,
                    // что в подсказке на карте (src/MutationMapTip.cs); rng — запасной путь.
                    // Ярус по акту: элитки 1–2 ярус I, 3–5 ярус II, 6+ ярус III; боссы — босс-пул.
                    int idx;
                    var coord = runState.CurrentMapCoord;
                    int row = coord?.row ?? rng.NextInt(1000), col = coord?.col ?? rng.NextInt(1000);
                    if (bossFight && act >= 3)
                    {
                        idx = HeavyMutations.IndexForBoss((uint)runState.Rng.Seed, row, col);
                        var name = await HeavyMutations.ApplyBoss(idx, enemy, act);
                        MutatedEnemies.Add(enemy);
                        Log.Info($"[kolya_mod] босс-мутация {name} на {enemy.Monster?.Id} (акт {act + 1})");
                        continue;
                    }
                    idx = BehaviorMutations.IndexFor((uint)runState.Rng.Seed, row, col);
                    if (act >= 5)
                    {
                        var name3 = await HeavyMutations.Apply3(
                            HeavyMutations.IndexFor3((uint)runState.Rng.Seed, row, col), enemy, act);
                        MutatedEnemies.Add(enemy);
                        Log.Info($"[kolya_mod] поведенческая мутация III {name3} на элитку {enemy.Monster?.Id} (акт {act + 1})");
                        continue;
                    }
                    if (act >= 2) idx += BehaviorMutations.TierCount;
                    var tierName = await BehaviorMutations.Apply(idx, enemy, act);
                    MutatedEnemies.Add(enemy);
                    Log.Info($"[kolya_mod] поведенческая мутация {tierName} на элитку {enemy.Monster?.Id} (акт {act + 1})");
                    continue;
                }
                var avail = pool.Where(p => !taken.Contains(p.Family)).ToList();
                if (avail.Count == 0) avail = pool;
                var pick = avail[rng.NextInt(avail.Count)];
                pool.Remove(pick);
                taken.Add(pick.Family);
                await pick.Apply(enemy, act);
                MutatedEnemies.Add(enemy);
                Log.Info($"[kolya_mod] мутация {pick.Name} на {enemy.Monster?.Id} (акт {act + 1})");
            }
        }
    }
}
