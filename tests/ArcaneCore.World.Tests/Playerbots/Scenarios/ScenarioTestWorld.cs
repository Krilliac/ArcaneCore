using System.Collections.Concurrent;
using ArcaneCore.Data;
using ArcaneCore.Data.Characters;
using ArcaneCore.Game;
using ArcaneCore.Game.GameObjects;
using ArcaneCore.Game.Maps;
using ArcaneCore.Game.Npc;
using ArcaneCore.Kernel.Accounts;
using ArcaneCore.Kernel.Characters;
using ArcaneCore.Kernel.Items;
using ArcaneCore.Kernel.Npc;
using ArcaneCore.Kernel.Quests;
using ArcaneCore.Kernel.Reputation;
using ArcaneCore.Kernel.WorldData.Creatures;
using ArcaneCore.Kernel.WorldData.GameObjects;
using ArcaneCore.Kernel.WorldData.Loot;
using ArcaneCore.Data.Content.Spells;
using ArcaneCore.TestSupport;
using ArcaneCore.World.Economy;
using ArcaneCore.World.Features;
using ArcaneCore.World.GameObjects;
using ArcaneCore.World.Npc;
using ArcaneCore.World.Playerbots;
using ArcaneCore.World.Playerbots.Scenarios;
using ArcaneCore.World.Tests.Duel;
using ArcaneCore.World.Tests.Items;
using ArcaneCore.World.Tests.Spells;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace ArcaneCore.World.Tests.Playerbots.Scenarios;

/// <summary>
/// One world for scenario tests: the ordinary <see cref="WorldTestHost"/> (real world thread and handlers) with the
/// world clock on manual (<see cref="WorldRuntime.UseManualClock"/>) plus a <see cref="ScenarioTimeProvider"/>, a SQLite
/// character database (bots, inventories, mail, quests and spells persist through the real EF stores), managed
/// playerbots enabled, and the small synthetic content of <see cref="ScenarioTestContent"/>.
/// </summary>
internal sealed class ScenarioTestWorld : IAsyncDisposable
{
    private readonly TempSqliteDatabase _database;
    private readonly ConcurrentDictionary<string, WorldTestClient> _prepared = new(StringComparer.OrdinalIgnoreCase);

    private ScenarioTestWorld(WorldTestHost host, ScenarioTimeProvider time, TempSqliteDatabase database)
    {
        Host = host;
        Time = time;
        _database = database;
        Bots = host.WorldServices.GetRequiredService<ManagedPlayerbotFeature>();
        Clock = ScenarioClock.Manual(host.World, time);
        QuestNpcOptions quests = host.WorldServices.GetRequiredService<QuestNpcFeature>().Options;
        quests.OrdinaryRewardQuestIds = [ScenarioTestContent.KillQuest];
        // A scenario wait gives a reply behind a database commit its whole step timeout in wall time. The reward settlement's own
        // wall-clock budget (5 s shipped) cancelled rewards whose SQLite save and commit ran slower than that under full-suite load:
        // nothing was rewarded, no SMSG_QUESTGIVER_QUEST_COMPLETE was sent, and the scenario timed out after 30 s. Match the
        // settlement budget to the scenario step timeout so only the scenario's own bound decides.
        quests.SettlementBudgetSeconds = (int)DefaultStepTimeout.TotalSeconds;
        // The economy (auction, mail, trade) and dungeon chest loot settlements have the same kind of wall-clock budget: under load an
        // auction cancel answered DATABASE once its commit outlasted 5 s.
        host.WorldServices.GetRequiredService<EconomyFeature>().Options.SettlementBudgetSeconds = (int)DefaultStepTimeout.TotalSeconds;
        if (host.WorldServices.GetService<GameObjectLootFeature>() is { } loot)
        {
            loot.ObjectOptions.LootSettlementBudgetSeconds = (int)DefaultStepTimeout.TotalSeconds;
        }
    }

    /// <summary>The step timeout of <see cref="RunAsync"/> without options (and of most scenario tests).</summary>
    public static TimeSpan DefaultStepTimeout { get; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Wall-clock hang bound of one scenario run, not a speed assertion: every wait keeps its own game-time budget. The run
    /// includes a cold first login and the world's ticks, which cost wall time in proportion to the host's load; 90 s cancelled
    /// the ship crossing in its fourth step after a 44 s login on a loaded node (gate 0c90a0289, whole test 3.5 min). In that log at least 8 other
    /// heavy bot-world tests (1 to 3 minutes each) ran in the same process on a 14-core node, and about 2 minutes passed before the scenario clock
    /// started; the evidence is CPU starvation by the suite's own parallelism, not a slow transport path (nothing was profiled).
    /// </summary>
    public static TimeSpan RunHangBound { get; } = TimeSpan.FromMinutes(5);

    public WorldTestHost Host { get; }

    public ScenarioTimeProvider Time { get; }

    public ManagedPlayerbotFeature Bots { get; }

    public ScenarioClock Clock { get; }

    public IServiceProvider Services => Host.WorldServices;

    /// <param name="configure">Extra services, registered after the synthetic content (a later registration of a store replaces it).</param>
    /// <param name="configureRuntime">World runtime options (for example terrain data under <c>Maps.DataDirectory</c>).</param>
    public static async Task<ScenarioTestWorld> StartAsync(Action<IServiceCollection>? configure = null, Action<WorldRuntimeOptions>? configureRuntime = null)
    {
        TempSqliteDatabase database = new("arcane-scenario-", pooling: false);
        WorldTestHost? host = null;
        ScenarioTestWorld? world = null;
        try
        {
            IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:Provider"] = "Sqlite",
                ["Database:ConnectionString"] = database.ConnectionString,
            }).Build();
            await using (ServiceProvider bootstrap = new ServiceCollection().AddLogging().AddCharacterDatabase(configuration).BuildServiceProvider())
            {
                await bootstrap.GetRequiredService<CharacterDbInitializer>().InitializeAsync();
            }

            var time = new ScenarioTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));
            host = WorldTestHost.Start(configure: configureRuntime, configureServices: services =>
            {
                services.AddCharacterDatabase(configuration);
                services.AddSingleton<TimeProvider>(time);
                services.AddSingleton<IWorldFeature, ManualClockFeature>();
                services.AddSingleton<IManagedPlayerbotProvisionStore>(sp => new MemoryProvisionStore(sp.GetRequiredService<IAccountStore>()));
                services.AddSingleton<IOptions<PlayerbotOptions>>(Options.Create(new PlayerbotOptions
                {
                    Enabled = true, MaxBots = 8, AllowedMaps = [0, 1], Scenarios = { Enabled = true },
                }));
                ScenarioTestContent.Register(services);
                configure?.Invoke(services);
            });
            world = new ScenarioTestWorld(host, time, database);
            await world.Bots.StartupAsync(default);
            return world;
        }
        catch
        {
            try
            {
                if (world is not null)
                {
                    await world.DisposeAsync();
                }
                else if (host is not null)
                {
                    await host.DisposeAsync();
                }
            }
            catch (Exception)
            {
                // keep the start failure; a cleanup fault here would hide it
            }
            finally { database.Dispose(); }

            throw;
        }
    }

    public Task<ScenarioReport> RunAsync(IPlayerbotScenario scenario, ScenarioRunOptions? options = null)
        => ScenarioRunner.RunAsync(scenario, Bots, Host.World, Services, Clock, options ?? new ScenarioRunOptions
        {
            StepTimeout = DefaultStepTimeout, MaxDuration = RunHangBound,
        });

    /// <summary>Run <paramref name="scenario"/> and fail the test with the whole report when it did not pass.</summary>
    public async Task<ScenarioReport> RunPassingAsync(IPlayerbotScenario scenario)
    {
        ScenarioReport report = await RunAsync(scenario);
        // Optional evidence trail: ARCANE_SCENARIO_REPORT_DIR collects every report (passing ones too).
        if (Environment.GetEnvironmentVariable("ARCANE_SCENARIO_REPORT_DIR") is { Length: > 0 } directory)
        {
            Directory.CreateDirectory(directory);
            await File.AppendAllTextAsync(Path.Combine(directory, scenario.Name + ".txt"), report.ToString());
        }

        Xunit.Assert.True(report.Passed, report.ToString());
        return report;
    }

    /// <summary>A real socket client (e.g. a GM) in this world; characters live in the SQLite store, not the host's memory store.</summary>
    /// <remarks>A character made earlier by <see cref="PrepareCharacterAsync"/> for <paramref name="account"/> is only logged in.</remarks>
    public async Task<WorldTestClient> EnterWorldAsync(string account, string character, AccountSecurity security)
    {
        if (!_prepared.TryRemove(account, out WorldTestClient? client))
        {
            client = await CreateCharacterClientAsync(account, character, security);
        }

        int id = (await WithScopeAsync(sp => sp.GetRequiredService<ICharacterStore>().GetAllIdentitiesAsync()))
            .Single(identity => identity.Name.Equals(character, StringComparison.OrdinalIgnoreCase)).Id;
        await client.LoginAsync((ulong)id);
        return client;
    }

    /// <summary>
    /// Create <paramref name="character"/> on a socket client now (authenticated, not logged in) and keep the client for a later
    /// <see cref="EnterWorldAsync"/>. Call it before adding bots: a create issued by EnterWorldAsync while bots run overlaps their
    /// character saves on this one SQLite file, and creating first removes that overlap.
    /// </summary>
    public async Task PrepareCharacterAsync(string account, string character, AccountSecurity security)
    {
        WorldTestClient client = await CreateCharacterClientAsync(account, character, security);
        Xunit.Assert.True(_prepared.TryAdd(account, client), $"account {account} was already prepared");
    }

    private async Task<WorldTestClient> CreateCharacterClientAsync(string account, string character, AccountSecurity security)
    {
        byte[] key = await Host.AddAccountAsync(account, security);
        WorldTestClient client = await Host.ConnectAsync();
        await client.AuthenticateAsync(account, key);
        await client.CreateCharacterAsync(character);
        return client;
    }

    /// <summary>
    /// Give every map a flat floor at the start height with a clear line of sight (WorldCollision), so autonomous bots can plan
    /// routes (PlayerbotNavigation refuses a route over unknown terrain). The scenario world otherwise has no terrain.
    /// </summary>
    public Task UseFlatFloorAsync() => Host.OnWorldAsync(() =>
    {
        Game.Maps.Collision.WorldCollision.Of(Host.World).Install(lineOfSight: new FlatFloor(ScenarioTestContent.StartZ));
        return true;
    });

    private sealed class FlatFloor(float height) : Game.Maps.Collision.ILineOfSight
    {
        public bool Enabled => true;

        public bool IsInLineOfSight(uint mapId, System.Numerics.Vector3 from, System.Numerics.Vector3 to, bool ignoreM2 = true) => true;

        public bool TryGetObjectHit(uint mapId, System.Numerics.Vector3 from, System.Numerics.Vector3 to, float modifyDistance,
            out System.Numerics.Vector3 hit)
        {
            hit = to;
            return false;
        }

        public float? GetModelHeight(uint mapId, float x, float y, float z, float maxSearchDistance) => height;

        public bool TryGetAreaInfo(uint mapId, float x, float y, float z, out Game.Maps.Collision.ModelAreaInfo info)
        {
            info = default;
            return false;
        }
    }

    public async Task<T> WithScopeAsync<T>(Func<IServiceProvider, Task<T>> read)
    {
        await using AsyncServiceScope scope = Services.CreateAsyncScope();
        return await read(scope.ServiceProvider);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            // A test that threw between PrepareCharacterAsync and EnterWorldAsync leaves its prepared client here.
            foreach (string account in _prepared.Keys)
            {
                if (_prepared.TryRemove(account, out WorldTestClient? prepared))
                {
                    await prepared.DisposeAsync();
                }
            }
        }
        finally
        {
            // One throwing client dispose must not skip the bot and host teardown.
            await Bots.ShutdownBeforeWorldStopAsync();
            try
            {
                await Host.DisposeAsync();
            }
            finally
            {
                _database.Dispose();
            }
        }
    }

    /// <summary>Switches the world to the manual clock before it starts (features attach before WorldRuntime.Start).</summary>
    private sealed class ManualClockFeature : IWorldFeature
    {
        public void Attach(WorldRuntime world) => world.UseManualClock();
    }

    /// <summary>Bot account provisioning on the host's in-memory account store (the auth database is not in this host).</summary>
    private sealed class MemoryProvisionStore(IAccountStore accounts) : IManagedPlayerbotProvisionStore
    {
        private readonly ConcurrentDictionary<Guid, ManagedPlayerbotProvision> _pending = new();

        public async Task<Account> CreateAsync(Guid botId, Account account, CancellationToken cancellationToken = default)
        {
            Account created = await accounts.CreateAsync(account, cancellationToken);
            _pending[botId] = new ManagedPlayerbotProvision(botId, created.Id, created.Username, 1);
            return created;
        }

        public Task<IReadOnlyList<ManagedPlayerbotProvision>> LoadPendingAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ManagedPlayerbotProvision>>([.. _pending.Values]);

        public Task<bool> CompleteAsync(Guid botId, int accountId, CancellationToken cancellationToken = default)
            => Task.FromResult(_pending.TryRemove(botId, out ManagedPlayerbotProvision? proof) && proof.AccountId == accountId);

        public Task<bool> RollbackEmptyOwnerAsync(Guid botId, int accountId, CancellationToken cancellationToken = default)
            => Task.FromResult(_pending.TryRemove(botId, out ManagedPlayerbotProvision? proof) && proof.AccountId == accountId);
    }
}

/// <summary>
/// The synthetic content of the scenario tests, around the human start (-8949.95, -132.49, 83.53) on map 0: a mailbox
/// and a quest giver beside it; a hostile wolf (loot: Linen Cloth and 10 copper) and a hostile kobold (the kill-quest
/// target) 60+ yards away, out of aggro range of the start; the Duel spell and flag; faction templates for a human
/// player, a hostile monster and a friendly Stormwind NPC.
/// </summary>
internal static class ScenarioTestContent
{
    public const float StartX = -8949.95f;
    public const float StartY = -132.49f;
    public const float StartZ = 83.53f;

    public const uint LinenCloth = 2589;
    public const uint WolfEntry = 990001;
    public const uint WolfSpawn = 990001;
    public const float WolfX = -8889.95f;
    public const float WolfY = -132.49f;
    public const uint WolfGold = 10;
    public const uint KoboldEntry = 990002;
    public const uint KoboldSpawn = 990002;
    public const float KoboldX = -8889.95f;
    public const float KoboldY = -52.49f;
    public const uint GiverEntry = 990010;
    public const uint GiverSpawn = 990010;
    public const uint KillQuest = 990100;
    public const uint KillQuestXp = 120;
    public const uint KillQuestMoney = 35;
    public const uint MailboxEntry = 990020;
    public const uint MailboxSpawn = 990020;

    /// <summary>A friendly Stormwind auctioneer 2 yards from the start, for the scenarios that need one (<see cref="UseAuctioneer"/>).</summary>
    public const uint AuctioneerEntry = 990040;
    public const uint AuctioneerSpawn = 990040;

    public static ObjectGuid Wolf => ObjectGuid.WithEntry(HighGuid.Unit, WolfEntry, WolfSpawn);

    public static ObjectGuid Kobold => ObjectGuid.WithEntry(HighGuid.Unit, KoboldEntry, KoboldSpawn);

    public static ObjectGuid Giver => ObjectGuid.WithEntry(HighGuid.Unit, GiverEntry, GiverSpawn);

    public static ObjectGuid Mailbox => ObjectGuid.WithEntry(HighGuid.GameObject, MailboxEntry, MailboxSpawn);

    /// <summary>Replace the creature content registered by <see cref="Register"/> with the same plus a Stormwind auctioneer beside the start (call it from the <c>configure</c> of <see cref="ScenarioTestWorld.StartAsync"/>).</summary>
    public static void UseAuctioneer(IServiceCollection services) => services.AddSingleton<ICreatureDataStore>(new ContentStore(auctioneer: true));

    /// <summary>The spells every scenario world loads (a content that adds its own spells extends these).</summary>
    public static SpellContent Spells()
    {
        SpellContent duel = DuelWorldHost.Content();
        return ScenarioClassContent.Extend(ClassScriptScenarioContent.Extend(duel with
        {
            Spells = [.. duel.Spells, .. ProcScenarioContent.Spells, .. UnitControlScenarioContent.Spells],
        }));
    }

    public static void Register(IServiceCollection services)
    {
        var items = new InMemoryItemTemplateSource();
        items.Templates.Add(new ItemTemplate
        {
            Entry = LinenCloth, Name = "Linen Cloth", Class = 7, SubClass = 0, Quality = 1, Stackable = 20, SellPrice = 13,
        });
        services.AddSingleton<IItemTemplateSource>(items);
        ScenarioClassContent.Register(services, items);
        services.AddSingleton<ISpellContentStore>(new InMemorySpellContentStore(Spells()));
        var store = new ContentStore();
        services.AddSingleton<ICreatureDataStore>(store);
        services.AddSingleton<IQuestContentStore>(store);
        services.AddScoped<IGameObjectDataStore>(_ => store);
        services.AddScoped<ILootDataStore>(_ => store);
        services.AddSingleton(new FactionTemplateCatalog(
        [
            new FactionTemplateRecord(1, 1, 0, OwnMask: 3, FriendlyMask: 2, HostileMask: 12),   // human player
            new FactionTemplateRecord(14, 14, 0, OwnMask: 8, FriendlyMask: 0, HostileMask: 1),  // monster
            new FactionTemplateRecord(12, 72, 0, OwnMask: 2, FriendlyMask: 2, HostileMask: 8),  // Stormwind
            new FactionTemplateRecord(2, 2, 0, OwnMask: 5, FriendlyMask: 4, HostileMask: 10),   // horde player (ScenarioClassContent)
        ]));
        // Faction 72 (Stormwind) is a reputation faction: the quest lookup reads the reaction through reputation.
        services.AddSingleton(new FactionCatalog([new FactionRecord(72, 0, [0, 0, 0, 0], [0, 0, 0, 0], [0, 0, 0, 0], [0, 0, 0, 0], name: "Stormwind")]));
    }

    private sealed class ContentStore : ICreatureDataStore, IQuestContentStore, IGameObjectDataStore, ILootDataStore
    {
        private readonly bool _auctioneer;

        public ContentStore(bool auctioneer = false) => _auctioneer = auctioneer;

        Task<CreatureContent> ICreatureDataStore.LoadAsync(CancellationToken cancellationToken) => Task.FromResult(new CreatureContent(
            [
                Hostile(WolfEntry, "Scenario Wolf"),
                Hostile(KoboldEntry, "Scenario Kobold"),
                ScenarioClassContent.Imp,
                .. _auctioneer ? new[] { Auctioneer() } : Array.Empty<CreatureTemplate>(),
                new CreatureTemplate
                {
                    Entry = GiverEntry, Name = "Scenario Marshal", Faction = 12, NpcFlags = (uint)NpcFlags.QuestGiver, DisplayIds = [49],
                    MinLevelHealth = 100, MaxLevelHealth = 100, ExtraFlags = Game.Creatures.Creature.ExtraFlagNoAggro,
                },
            ],
            [
                new CreatureSpawn { Guid = WolfSpawn, Entry = WolfEntry, MapId = 0, X = WolfX, Y = WolfY, Z = StartZ },
                new CreatureSpawn { Guid = KoboldSpawn, Entry = KoboldEntry, MapId = 0, X = KoboldX, Y = KoboldY, Z = StartZ },
                new CreatureSpawn { Guid = GiverSpawn, Entry = GiverEntry, MapId = 0, X = StartX + 3f, Y = StartY, Z = StartZ, Orientation = MathF.PI },
                .. _auctioneer ? new[] { new CreatureSpawn { Guid = AuctioneerSpawn, Entry = AuctioneerEntry, MapId = 0, X = StartX + 2f, Y = StartY + 2f, Z = StartZ, Orientation = MathF.PI } } : Array.Empty<CreatureSpawn>(),
            ], [], [], []));

        Task<QuestContent> IQuestContentStore.LoadAsync(CancellationToken cancellationToken) => Task.FromResult(new QuestContent(
            [new QuestTemplate
            {
                Entry = KillQuest, Method = 2, MinLevel = 1, QuestLevel = 1, RequiredRaces = 77, Title = "Scenario culling",
                ReqCreatureOrGOId1 = (int)KoboldEntry, ReqCreatureOrGOCount1 = 1, RewXP = KillQuestXp, RewOrReqMoney = (int)KillQuestMoney,
            }],
            [new CreatureQuestRelation { Id = GiverEntry, Quest = KillQuest }],
            [new CreatureQuestRelation { Id = GiverEntry, Quest = KillQuest }]));

        Task<GameObjectContent> IGameObjectDataStore.LoadAsync(CancellationToken cancellationToken)
        {
            var mailbox = new GameObjectTemplate
            {
                Entry = MailboxEntry, Type = (uint)GameObjectType.Mailbox, DisplayId = 3, Name = "Mailbox", Data = new uint[GameObjectTemplate.DataCount],
            };
            var flag = new GameObjectTemplate
            {
                Entry = DuelWorldHost.FlagEntry, Type = (uint)GameObjectType.DuelArbiter, DisplayId = 787, Name = "Duel Flag",
                Data = new uint[GameObjectTemplate.DataCount],
            };
            return Task.FromResult(new GameObjectContent([mailbox, flag],
                [new GameObjectSpawn { Guid = MailboxSpawn, Entry = MailboxEntry, MapId = 0, X = StartX, Y = StartY - 2f, Z = StartZ }],
                [], [], []));
        }

        Task<LootContent> ILootDataStore.LoadAsync(CancellationToken cancellationToken) => Task.FromResult(new LootContent(
            [(LootTableKind.Creature, new LootStoreRow(WolfEntry, LinenCloth, 100f, 0, 1, 1))],
            [new CreatureLootInfo(WolfEntry, WolfEntry, 0, WolfGold, WolfGold)]));

        private static CreatureTemplate Auctioneer() => new()
        {
            Entry = AuctioneerEntry, Name = "Scenario Auctioneer", Faction = 12, NpcFlags = (uint)NpcFlags.Auctioneer, DisplayIds = [49],
            MinLevelHealth = 100, MaxLevelHealth = 100, ExtraFlags = Game.Creatures.Creature.ExtraFlagNoAggro,
        };

        private static CreatureTemplate Hostile(uint entry, string name) => new()
        {
            Entry = entry, Name = name, Faction = 14, CreatureType = 1, MinLevel = 1, MaxLevel = 1, DisplayIds = [903],
            MinLevelHealth = 14, MaxLevelHealth = 14, MinMeleeDamage = 1, MaxMeleeDamage = 2, MeleeBaseAttackTime = 2000,
        };
    }
}
