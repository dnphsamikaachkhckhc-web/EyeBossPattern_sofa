using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using TerrariaApi.Server;
using TShockAPI;

namespace EyeBossPattern_sofa
{
    internal sealed class BossMiscEntitySource : IEntitySource
    {
    }

    internal sealed class SphereRuntimeState
    {
        public int ElapsedTicks { get; set; }
        public bool HasDashed { get; set; }
        public Vector2 DashDirection { get; set; }
    }

    internal sealed class EyeBossFightState
    {
        public int BossIndex { get; set; }
        public bool Phase2Started { get; set; }
        public bool IsTransforming { get; set; }
        public int TransformTimerTicks { get; set; }

        public int SphereSpawnTimerTicks { get; set; }
        public readonly Dictionary<int, int> PlayerTrueEyes = new Dictionary<int, int>(); // playerIndex -> npcIndex
        public readonly Dictionary<int, SphereRuntimeState> ActiveSpheres = new Dictionary<int, SphereRuntimeState>(); // projIndex -> state
    }

    [ApiVersion(2, 1)]
    public class EyeBossPatternPlugin : TerrariaPlugin
    {
        public override string Name => "EyeBossPattern_sofa";
        public override string Author => "Shokuya";
        public override string Description => "Eye of Cthulhu custom Phase 2 pattern with synced hitboxes, True Eyes, and dodgeable Phantasmal Spheres.";
        public override Version Version => new Version(2, 6, 1);

        private const int TargetMaxHp = 10429;
        private const int TransformInvulnTicks = 180; // 3 วินาที
        private const int SphereIntervalTicks = 600;   // ทุก 10 วินาที
        private const int SphereTrackTicks = 210;      // รวมเวลาลอยเหนือหัวและพุ่ง (3.5 วินาที)
        private const int SphereHoverTicks = 120;      // 2 วินาทีแรกที่ลอยอยู่เหนือหัวผู้เล่น
        private const float SphereAboveHeadOffsetY = -150f;
        private const float SphereDashSpeed = 10.5f;     // ความเร็วพุ่งพอให้ผู้เล่นรองเท้าวิ่งหลบได้

        private readonly Dictionary<int, EyeBossFightState> _activeFights = new Dictionary<int, EyeBossFightState>();
        private int _syncTickCounter = 0;

        public EyeBossPatternPlugin(Main game) : base(game) { }

        public override void Initialize()
        {
            ServerApi.Hooks.NpcSpawn.Register(this, OnNpcSpawn);
            ServerApi.Hooks.NpcStrike.Register(this, OnNpcStrike);
            ServerApi.Hooks.NpcKilled.Register(this, OnNpcKilled);
            ServerApi.Hooks.GameUpdate.Register(this, OnGameUpdate);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                ServerApi.Hooks.NpcSpawn.Deregister(this, OnNpcSpawn);
                ServerApi.Hooks.NpcStrike.Deregister(this, OnNpcStrike);
                ServerApi.Hooks.NpcKilled.Deregister(this, OnNpcKilled);
                ServerApi.Hooks.GameUpdate.Deregister(this, OnGameUpdate);
            }
            base.Dispose(disposing);
        }

        private void OnNpcSpawn(NpcSpawnEventArgs args)
        {
            if (args.NpcId < 0 || args.NpcId >= Main.maxNPCs) return;
            NPC npc = Main.npc[args.NpcId];
            if (npc == null || !npc.active || npc.type != NPCID.EyeofCthulhu) return;

            SetupEyeBoss(npc);
        }

        private void SetupEyeBoss(NPC npc)
        {
            npc.lifeMax = TargetMaxHp;
            npc.life = TargetMaxHp;
            npc.netUpdate = true;
            NetMessage.SendData((int)PacketTypes.NpcUpdate, -1, -1, null, npc.whoAmI);

            _activeFights[npc.whoAmI] = new EyeBossFightState
            {
                BossIndex = npc.whoAmI
            };
        }

        private void OnNpcStrike(NpcStrikeEventArgs args)
        {
            if (args.Npc == null || !args.Npc.active) return;

            if (args.Npc.type == NPCID.MoonLordFreeEye)
            {
                args.Damage = 0;
                args.Handled = true;
                return;
            }

            if (args.Npc.type != NPCID.EyeofCthulhu) return;

            if (!_activeFights.TryGetValue(args.Npc.whoAmI, out var state))
            {
                SetupEyeBoss(args.Npc);
                state = _activeFights[args.Npc.whoAmI];
            }

            if (state.IsTransforming)
            {
                args.Damage = 0;
                args.Handled = true;
            }
        }

        private void OnNpcKilled(NpcKilledEventArgs args)
        {
            if (args.npc == null) return;
            if (_activeFights.TryGetValue(args.npc.whoAmI, out var state))
            {
                CleanupFightEntities(state);
                _activeFights.Remove(args.npc.whoAmI);
            }
        }

        private void OnGameUpdate(EventArgs args)
        {
            _syncTickCounter++;
            bool shouldSyncPositions = (_syncTickCounter % 3 == 0);

            var finishedFights = new List<int>();

            foreach (var kv in _activeFights)
            {
                int bossIdx = kv.Key;
                EyeBossFightState state = kv.Value;

                if (bossIdx < 0 || bossIdx >= Main.maxNPCs || Main.npc[bossIdx] == null || !Main.npc[bossIdx].active || Main.npc[bossIdx].type != NPCID.EyeofCthulhu)
                {
                    CleanupFightEntities(state);
                    finishedFights.Add(bossIdx);
                    continue;
                }

                NPC boss = Main.npc[bossIdx];

                if (!state.Phase2Started && (boss.life <= boss.lifeMax / 2 || boss.ai[0] >= 1f))
                {
                    state.Phase2Started = true;
                    state.IsTransforming = true;
                    state.TransformTimerTicks = TransformInvulnTicks;
                    boss.dontTakeDamage = true;
                    boss.velocity = Vector2.Zero;
                    SyncNpcExact(boss);
                }

                if (state.IsTransforming)
                {
                    state.TransformTimerTicks--;
                    boss.dontTakeDamage = true;
                    boss.velocity *= 0.85f;
                    boss.life = boss.lifeMax;
                    if (shouldSyncPositions) SyncNpcExact(boss);

                    if (state.TransformTimerTicks <= 0)
                    {
                        state.IsTransforming = false;
                        boss.dontTakeDamage = false;
                        boss.life = boss.lifeMax;
                        SyncNpcExact(boss);
                    }
                    continue;
                }

                if (state.Phase2Started)
                {
                    UpdatePhase2TrueEyesAndSpheres(boss, state, shouldSyncPositions);
                }
            }

            foreach (int id in finishedFights)
            {
                _activeFights.Remove(id);
            }
        }

        private void UpdatePhase2TrueEyesAndSpheres(NPC boss, EyeBossFightState state, bool shouldSync)
        {
            state.SphereSpawnTimerTicks++;
            bool spawnSphereNow = false;
            if (state.SphereSpawnTimerTicks >= SphereIntervalTicks)
            {
                state.SphereSpawnTimerTicks = 0;
                spawnSphereNow = true;
            }

            for (int i = 0; i < TShock.Players.Length; i++)
            {
                TSPlayer player = TShock.Players[i];
                if (player == null || !player.Active || player.Dead || player.TPlayer == null)
                {
                    RemoveTrueEyeForPlayer(state, i);
                    continue;
                }

                int eyeIdx = EnsureTrueEyeAbovePlayer(state, i, player.TPlayer.Center);
                if (eyeIdx >= 0 && eyeIdx < Main.maxNPCs && Main.npc[eyeIdx].active)
                {
                    NPC eye = Main.npc[eyeIdx];
                    Vector2 targetHover = player.TPlayer.Center + new Vector2(0f, SphereAboveHeadOffsetY);

                    eye.Center = Vector2.Lerp(eye.Center, targetHover, 0.25f);
                    eye.velocity = Vector2.Zero;
                    eye.aiStyle = -1;
                    eye.dontTakeDamage = true;

                    Vector2 lookDir = player.TPlayer.Center - eye.Center;
                    if (lookDir != Vector2.Zero)
                    {
                        eye.rotation = (float)Math.Atan2(lookDir.Y, lookDir.X) - MathHelper.PiOver2;
                    }

                    if (shouldSync)
                    {
                        SyncNpcExact(eye);
                    }

                    if (spawnSphereNow)
                    {
                        SpawnTrackingSphere(eye.Center, player.TPlayer.Center, state);
                    }
                }
            }

            var expiredSpheres = new List<int>();
            foreach (var kv in new Dictionary<int, SphereRuntimeState>(state.ActiveSpheres))
            {
                int projIdx = kv.Key;
                SphereRuntimeState sphereState = kv.Value;
                sphereState.ElapsedTicks++;

                if (projIdx < 0 || projIdx >= Main.maxProjectiles || !Main.projectile[projIdx].active)
                {
                    expiredSpheres.Add(projIdx);
                    continue;
                }

                Projectile proj = Main.projectile[projIdx];

                if (sphereState.ElapsedTicks >= SphereTrackTicks)
                {
                    proj.Kill();
                    expiredSpheres.Add(projIdx);
                    continue;
                }

                Player nearest = FindNearestAlivePlayer(proj.Center);
                if (sphereState.ElapsedTicks < SphereHoverTicks)
                {
                    if (nearest != null)
                    {
                        Vector2 aboveHead = nearest.Center + new Vector2(0f, SphereAboveHeadOffsetY);
                        Vector2 toAboveHead = aboveHead - proj.Center;
                        float dist = toAboveHead.Length();
                        if (dist > 4f)
                        {
                            Vector2 dirAbove = toAboveHead / dist;
                            float hoverSpeed = Math.Min(dist * 0.2f, 12f);
                            proj.velocity = Vector2.Lerp(proj.velocity, dirAbove * hoverSpeed, 0.25f);
                        }
                        else
                        {
                            proj.velocity = Vector2.Zero;
                        }

                        if (shouldSync)
                        {
                            NetMessage.SendData((int)PacketTypes.ProjectileNew, -1, -1, null, projIdx);
                        }
                    }
                }
                else
                {
                    if (!sphereState.HasDashed)
                    {
                        sphereState.HasDashed = true;
                        Vector2 targetPos = nearest != null ? nearest.Center : (proj.Center + new Vector2(0f, 200f));
                        Vector2 dir = targetPos - proj.Center;
                        if (dir == Vector2.Zero) dir = Vector2.UnitY;
                        dir.Normalize();
                        sphereState.DashDirection = dir;
                    }

                    proj.velocity = sphereState.DashDirection * SphereDashSpeed;
                    if (shouldSync)
                    {
                        NetMessage.SendData((int)PacketTypes.ProjectileNew, -1, -1, null, projIdx);
                    }
                }
            }

            foreach (int p in expiredSpheres)
            {
                state.ActiveSpheres.Remove(p);
            }
        }

        private Player FindNearestAlivePlayer(Vector2 origin)
        {
            Player nearest = null;
            float bestDistSq = float.MaxValue;

            for (int i = 0; i < Main.maxPlayers; i++)
            {
                Player p = Main.player[i];
                if (p != null && p.active && !p.dead)
                {
                    float dSq = Vector2.DistanceSquared(origin, p.Center);
                    if (dSq < bestDistSq)
                    {
                        bestDistSq = dSq;
                        nearest = p;
                    }
                }
            }
            return nearest;
        }

        private int EnsureTrueEyeAbovePlayer(EyeBossFightState state, int playerIndex, Vector2 playerCenter)
        {
            if (state.PlayerTrueEyes.TryGetValue(playerIndex, out int existingIdx))
            {
                if (existingIdx >= 0 && existingIdx < Main.maxNPCs && Main.npc[existingIdx].active && Main.npc[existingIdx].type == NPCID.MoonLordFreeEye)
                {
                    return existingIdx;
                }
            }

            int spawned = SpawnTrueEyeAt(playerCenter + new Vector2(0f, SphereAboveHeadOffsetY));
            if (spawned >= 0)
            {
                state.PlayerTrueEyes[playerIndex] = spawned;
            }
            return spawned;
        }

        private void RemoveTrueEyeForPlayer(EyeBossFightState state, int playerIndex)
        {
            if (state.PlayerTrueEyes.TryGetValue(playerIndex, out int eyeIdx))
            {
                DespawnNpcSafely(eyeIdx);
                state.PlayerTrueEyes.Remove(playerIndex);
            }
        }

        private int SpawnTrueEyeAt(Vector2 centerPos)
        {
            int idx = NPC.NewNPC(new BossMiscEntitySource(), (int)centerPos.X, (int)centerPos.Y, NPCID.MoonLordFreeEye);
            if (idx < 0 || idx >= Main.maxNPCs) return -1;

            NPC eye = Main.npc[idx];
            eye.Center = centerPos;
            eye.aiStyle = -1;
            eye.dontTakeDamage = true;
            eye.noGravity = true;
            eye.noTileCollide = true;
            SyncNpcExact(eye);
            return idx;
        }

        private void SpawnTrackingSphere(Vector2 originCenter, Vector2 targetCenter, EyeBossFightState state)
        {
            Vector2 aboveHead = targetCenter + new Vector2(0f, SphereAboveHeadOffsetY);
            Vector2 dir = aboveHead - originCenter;
            if (dir == Vector2.Zero) dir = Vector2.UnitY;
            dir.Normalize();

            int projIdx = Projectile.NewProjectile(
                new BossMiscEntitySource(),
                originCenter,
                dir * 3f,
                ProjectileID.PhantasmalSphere,
                35,
                1f,
                255
            );

            if (projIdx >= 0 && projIdx < Main.maxProjectiles)
            {
                Main.projectile[projIdx].hostile = true;
                Main.projectile[projIdx].friendly = false;
                NetMessage.SendData((int)PacketTypes.ProjectileNew, -1, -1, null, projIdx);
                state.ActiveSpheres[projIdx] = new SphereRuntimeState();
            }
        }

        private void SyncNpcExact(NPC npc)
        {
            if (npc == null || !npc.active) return;
            npc.netUpdate = true;
            NetMessage.SendData((int)PacketTypes.NpcUpdate, -1, -1, null, npc.whoAmI);
        }

        private void DespawnNpcSafely(int npcIdx)
        {
            if (npcIdx < 0 || npcIdx >= Main.maxNPCs) return;
            NPC n = Main.npc[npcIdx];
            if (n != null && n.active)
            {
                n.active = false;
                n.netUpdate = true;
                NetMessage.SendData((int)PacketTypes.NpcUpdate, -1, -1, null, npcIdx);
            }
        }

        private void CleanupFightEntities(EyeBossFightState state)
        {
            foreach (int eyeIdx in state.PlayerTrueEyes.Values)
            {
                DespawnNpcSafely(eyeIdx);
            }
            state.PlayerTrueEyes.Clear();

            foreach (int projIdx in state.ActiveSpheres.Keys)
            {
                if (projIdx >= 0 && projIdx < Main.maxProjectiles && Main.projectile[projIdx].active)
                {
                    Main.projectile[projIdx].Kill();
                }
            }
            state.ActiveSpheres.Clear();
        }
    }
}
