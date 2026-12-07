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

    internal sealed class EyeBossFightState
    {
        public int BossIndex { get; set; }
        public bool Phase2Started { get; set; }
        public bool IsTransforming { get; set; }
        public int TransformTimerTicks { get; set; }

        public int SphereSpawnTimerTicks { get; set; }
        public readonly Dictionary<int, int> PlayerTrueEyes = new Dictionary<int, int>(); // playerIndex -> npcIndex
        public readonly Dictionary<int, int> ActiveSpheres = new Dictionary<int, int>(); // projIndex -> lifeTicks

        public bool Phase3Started { get; set; }
        public int Phase3TimerTicks { get; set; }
        public Vector2 ArenaCenter { get; set; }
        public bool ArenaLockedOnce { get; set; }
        public readonly List<int> CircleTrueEyes = new List<int>();
        public readonly List<int> ActiveLasers = new List<int>();
    }

    [ApiVersion(2, 1)]
    public class EyeBossPatternPlugin : TerrariaPlugin
    {
        public override string Name => "EyeBossPattern_sofa";
        public override string Author => "Shokuya";
        public override string Description => "Eye of Cthulhu custom Phase 2 & Phase 3 pattern with synced hitboxes, True Eyes, tracking Phantasmal Spheres, and Sans-style laser circle.";
        public override Version Version => new Version(2, 5, 2);

        private const int TargetMaxHp = 10429;
        private const int TransformInvulnTicks = 180; // 3 วินาที
        private const int SphereIntervalTicks = 600;   // ทุก 10 วินาที
        private const int SphereTrackTicks = 180;      // ไล่ตามและพุ่งภายใน 3 วินาที
        private const int Phase3DurationTicks = 420;   // 7 วินาที (รวมเวลาชาร์จและยิงเลเซอร์)
        private const int Phase3LaserStartTick = 120;  // เริ่มยิงเลเซอร์หลังเข้าเฟส 2 วินาที
        private const int CircleEyeCount = 6;
        private const float CircleRadius = 340f;
        private const float ArenaLimitRadius = 260f;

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

            // ป้องกันการตีลูกตา True Eye ให้ตายก่อนบอส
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

            // ตีได้ดาเมจ 0 ตอนที่บอสอมตะ หรือตอนเฟส 3 ที่ยังมีเลเซอร์ค้างอยู่
            bool hasLaser = HasAnyActiveLaser(state);
            if (state.IsTransforming || (state.Phase3Started && hasLaser))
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

                // ตรวจจับเข้าเฟส 2
                if (!state.Phase2Started && (boss.life <= boss.lifeMax / 2 || boss.ai[0] >= 1f))
                {
                    state.Phase2Started = true;
                    state.IsTransforming = true;
                    state.TransformTimerTicks = TransformInvulnTicks;
                    boss.dontTakeDamage = true;
                    boss.velocity = Vector2.Zero;
                    SyncNpcExact(boss);
                }

                // ช่วงแปลงร่างเฟส 2: อมตะ + ฮีลเต็ม 100%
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

                // ตรวจจับเข้าเฟส 3 (เลือดเหลือ <= 10%)
                if (state.Phase2Started && !state.Phase3Started && boss.life <= (int)(boss.lifeMax * 0.10f))
                {
                    StartPhase3(boss, state);
                }

                if (state.Phase3Started)
                {
                    UpdatePhase3(boss, state, shouldSyncPositions);
                }
                else if (state.Phase2Started)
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
                    Vector2 targetHover = player.TPlayer.Center + new Vector2(0f, -150f);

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

            // อัปเดตลูกบอล Phantasmal Sphere ให้ติดตามและพุ่งเข้าหาผู้เล่นด้วยความเร็วสูงภายใน 3 วินาที
            var expiredSpheres = new List<int>();
            foreach (var kv in new Dictionary<int, int>(state.ActiveSpheres))
            {
                int projIdx = kv.Key;
                int elapsed = kv.Value + 1;

                if (projIdx < 0 || projIdx >= Main.maxProjectiles || !Main.projectile[projIdx].active)
                {
                    expiredSpheres.Add(projIdx);
                    continue;
                }

                Projectile proj = Main.projectile[projIdx];
                state.ActiveSpheres[projIdx] = elapsed;

                if (elapsed >= SphereTrackTicks)
                {
                    proj.Kill();
                    expiredSpheres.Add(projIdx);
                    continue;
                }

                Player nearest = FindNearestAlivePlayer(proj.Center);
                if (nearest != null)
                {
                    Vector2 toPlayer = nearest.Center - proj.Center;
                    if (toPlayer != Vector2.Zero)
                    {
                        toPlayer.Normalize();
                        if (elapsed < 120)
                        {
                            proj.velocity = Vector2.Lerp(proj.velocity, toPlayer * 6f, 0.12f);
                        }
                        else
                        {
                            // พุ่งด้วยความเร็วสูงในช่วงท้ายก่อนครบ 3 วินาที
                            proj.velocity = toPlayer * 28f;
                        }

                        if (shouldSync)
                        {
                            NetMessage.SendData((int)PacketTypes.ProjectileNew, -1, -1, null, projIdx);
                        }
                    }
                }
            }

            foreach (int p in expiredSpheres)
            {
                state.ActiveSpheres.Remove(p);
            }
        }

        private void StartPhase3(NPC boss, EyeBossFightState state)
        {
            state.Phase3Started = true;
            state.Phase3TimerTicks = 0;
            state.ArenaLockedOnce = false;

            foreach (int eyeIdx in state.PlayerTrueEyes.Values)
            {
                DespawnNpcSafely(eyeIdx);
            }
            state.PlayerTrueEyes.Clear();

            Player anchorPlayer = FindNearestAlivePlayer(boss.Center);
            state.ArenaCenter = anchorPlayer != null ? anchorPlayer.Center : boss.Center;

            TShock.Utils.Broadcast("You cannot escape my sight now...", Color.Crimson);

            // ดึงผู้เล่นทุกคนเข้ามารวมในวงกลมเดียวกัน
            for (int i = 0; i < TShock.Players.Length; i++)
            {
                TSPlayer p = TShock.Players[i];
                if (p != null && p.Active && !p.Dead && p.TPlayer != null)
                {
                    p.TPlayer.velocity = Vector2.Zero;
                    p.Teleport(state.ArenaCenter.X, state.ArenaCenter.Y);
                }
            }

            for (int i = 0; i < CircleEyeCount; i++)
            {
                float angle = MathHelper.TwoPi * i / CircleEyeCount;
                Vector2 spawnPos = state.ArenaCenter + new Vector2((float)Math.Cos(angle), (float)Math.Sin(angle)) * CircleRadius;
                int idx = SpawnTrueEyeAt(spawnPos);
                if (idx >= 0)
                {
                    state.CircleTrueEyes.Add(idx);
                }
            }
        }

        private void UpdatePhase3(NPC boss, EyeBossFightState state, bool shouldSync)
        {
            state.Phase3TimerTicks++;

            // บอสลอยอยู่ด้านบนจ้องผู้เล่นในวงกลม
            boss.aiStyle = -1;
            boss.velocity = Vector2.Zero;
            Vector2 watchPos = state.ArenaCenter + new Vector2(0f, -340f);
            boss.Center = Vector2.Lerp(boss.Center, watchPos, 0.25f);

            Player focusPlayer = FindNearestAlivePlayer(state.ArenaCenter);
            Vector2 lookTarget = focusPlayer != null ? focusPlayer.Center : state.ArenaCenter;
            Vector2 lookDir = lookTarget - boss.Center;
            if (lookDir != Vector2.Zero)
            {
                boss.rotation = (float)Math.Atan2(lookDir.Y, lookDir.X) - MathHelper.PiOver2;
            }

            // ขังผู้เล่นให้อยู่ในวงกลมเดียวกัน
            for (int i = 0; i < TShock.Players.Length; i++)
            {
                TSPlayer p = TShock.Players[i];
                if (p == null || !p.Active || p.Dead || p.TPlayer == null) continue;

                Vector2 offset = p.TPlayer.Center - state.ArenaCenter;
                float dist = offset.Length();
                if (dist > ArenaLimitRadius && dist > 0.01f)
                {
                    Vector2 clampedPos = state.ArenaCenter + (offset / dist) * ArenaLimitRadius;
                    p.TPlayer.Center = clampedPos;
                    p.TPlayer.velocity = Vector2.Zero;
                    NetMessage.SendData((int)PacketTypes.PlayerUpdate, -1, -1, null, p.Index);
                }
            }

            for (int i = 0; i < state.CircleTrueEyes.Count; i++)
            {
                int eyeIdx = state.CircleTrueEyes[i];
                if (eyeIdx < 0 || eyeIdx >= Main.maxNPCs || !Main.npc[eyeIdx].active) continue;

                NPC eye = Main.npc[eyeIdx];
                float baseAngle = (MathHelper.TwoPi * i / CircleEyeCount) + (state.Phase3TimerTicks * 0.015f);
                Vector2 targetPos = state.ArenaCenter + new Vector2((float)Math.Cos(baseAngle), (float)Math.Sin(baseAngle)) * CircleRadius;

                eye.Center = targetPos;
                eye.velocity = Vector2.Zero;
                eye.aiStyle = -1;
                eye.dontTakeDamage = true;

                Vector2 aimDir = state.ArenaCenter - eye.Center;
                if (aimDir != Vector2.Zero)
                {
                    eye.rotation = (float)Math.Atan2(aimDir.Y, aimDir.X) - MathHelper.PiOver2;
                }

                if (shouldSync) SyncNpcExact(eye);

                if (state.Phase3TimerTicks >= Phase3LaserStartTick &&
                    state.Phase3TimerTicks < Phase3DurationTicks - 30 &&
                    state.Phase3TimerTicks % 18 == 0)
                {
                    FireSyncedLaser(eye.Center, aimDir, state);
                }
            }

            // ผู้เล่นทำดาเมจบอสได้เฉพาะตอนที่ไม่มีเลเซอร์ค้างอยู่
            bool hasActiveLaser = HasAnyActiveLaser(state);
            boss.dontTakeDamage = hasActiveLaser;
            if (shouldSync) SyncNpcExact(boss);

            if (state.Phase3TimerTicks >= Phase3DurationTicks && !hasActiveLaser)
            {
                state.Phase3Started = false;
                boss.dontTakeDamage = false;
                boss.aiStyle = 4;
                SyncNpcExact(boss);

                foreach (int eyeIdx in state.CircleTrueEyes)
                {
                    DespawnNpcSafely(eyeIdx);
                }
                state.CircleTrueEyes.Clear();
                state.ActiveLasers.Clear();
            }
        }

        private bool HasAnyActiveLaser(EyeBossFightState state)
        {
            for (int i = state.ActiveLasers.Count - 1; i >= 0; i--)
            {
                int projIdx = state.ActiveLasers[i];
                if (projIdx < 0 || projIdx >= Main.maxProjectiles)
                {
                    state.ActiveLasers.RemoveAt(i);
                    continue;
                }

                Projectile p = Main.projectile[projIdx];
                if (p == null || !p.active || p.timeLeft <= 0)
                {
                    state.ActiveLasers.RemoveAt(i);
                }
            }
            return state.ActiveLasers.Count > 0;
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

            int spawned = SpawnTrueEyeAt(playerCenter + new Vector2(0f, -150f));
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
            Vector2 dir = targetCenter - originCenter;
            if (dir == Vector2.Zero) dir = Vector2.UnitY;
            dir.Normalize();

            int projIdx = Projectile.NewProjectile(
                new BossMiscEntitySource(),
                originCenter,
                dir * 6f,
                ProjectileID.PhantasmalSphere,
                35,
                1f,
                Main.myPlayer
            );

            if (projIdx >= 0 && projIdx < Main.maxProjectiles)
            {
                Main.projectile[projIdx].hostile = true;
                Main.projectile[projIdx].friendly = false;
                NetMessage.SendData((int)PacketTypes.ProjectileNew, -1, -1, null, projIdx);
                state.ActiveSpheres[projIdx] = 0;
            }
        }

        private void FireSyncedLaser(Vector2 originCenter, Vector2 direction, EyeBossFightState state)
        {
            if (direction == Vector2.Zero) direction = Vector2.UnitY;
            direction.Normalize();

            int projIdx = Projectile.NewProjectile(
                new BossMiscEntitySource(),
                originCenter,
                direction * 18f,
                ProjectileID.PhantasmalDeathray,
                55,
                1f,
                Main.myPlayer
            );

            if (projIdx >= 0 && projIdx < Main.maxProjectiles)
            {
                Main.projectile[projIdx].hostile = true;
                Main.projectile[projIdx].friendly = false;
                Main.projectile[projIdx].timeLeft = 60;
                NetMessage.SendData((int)PacketTypes.ProjectileNew, -1, -1, null, projIdx);
                state.ActiveLasers.Add(projIdx);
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

            foreach (int eyeIdx in state.CircleTrueEyes)
            {
                DespawnNpcSafely(eyeIdx);
            }
            state.CircleTrueEyes.Clear();

            foreach (int projIdx in state.ActiveSpheres.Keys)
            {
                if (projIdx >= 0 && projIdx < Main.maxProjectiles && Main.projectile[projIdx].active)
                {
                    Main.projectile[projIdx].Kill();
                }
            }
            state.ActiveSpheres.Clear();

            foreach (int projIdx in state.ActiveLasers)
            {
                if (projIdx >= 0 && projIdx < Main.maxProjectiles && Main.projectile[projIdx].active)
                {
                    Main.projectile[projIdx].Kill();
                }
            }
            state.ActiveLasers.Clear();
        }
    }
}
