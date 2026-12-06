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
    [ApiVersion(2, 1)]
    public class EyeBossPlugin : TerrariaPlugin
    {
        public override string Name => "EyeBossPattern_sofa";
        public override string Author => "Shokuya";
        public override Version Version => new Version(1, 5, 7);

        private const int CircleEyeCount = 10;
        private const float CircleRadius = 280f;
        private const float ArenaMaxRadius = 290f;
        private const int LaserDurationTicks = 45;

        private const int SphereFollowTicks = 180;
        private const float SphereFollowLerp = 0.08f;
        private const float SphereDashSpeed = 48f;

        private const int BossHoverTicks = 70;
        private const int BossDashTicks = 28;
        private const float BossDashSpeed = 36f;

        private class BossState
        {
            public bool MaxHpSet = false;
            public bool SawTransform = false;
            public bool IsTransforming = false;
            public bool Phase2Completed = false;
            public int Phase2Timer = 0;

            public bool Phase3Triggered = false;
            public int Phase3Timer = 0;
            public float CircleAngleOffset = 0f;
            public Vector2 ArenaCenter = Vector2.Zero;

            public bool IsDashingAtPlayer = false;
            public int DashStateTimer = 0;
            public Vector2 DashVelocity = Vector2.Zero;

            public readonly Dictionary<int, int> PlayerTrueEyes = new Dictionary<int, int>();
            public readonly List<int> CircleTrueEyes = new List<int>();
            public readonly List<int> ActiveLasers = new List<int>();
        }

        private class SphereTask
        {
            public int ProjIndex;
            public int TargetPlayerIndex;
            public int Timer;
            public bool Launched;
        }

        private readonly Dictionary<int, BossState> _bossStates = new Dictionary<int, BossState>();
        private readonly HashSet<int> _managedTrueEyes = new HashSet<int>();
        private readonly List<SphereTask> _activeSpheres = new List<SphereTask>();

        public EyeBossPlugin(Main game) : base(game) { }

        public override void Initialize()
        {
            ServerApi.Hooks.NpcStrike.Register(this, OnNpcStrike);
            ServerApi.Hooks.NpcKilled.Register(this, OnNpcKilled);
            ServerApi.Hooks.GameUpdate.Register(this, OnGameUpdate);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                ServerApi.Hooks.NpcStrike.Deregister(this, OnNpcStrike);
                ServerApi.Hooks.NpcKilled.Deregister(this, OnNpcKilled);
                ServerApi.Hooks.GameUpdate.Deregister(this, OnGameUpdate);
            }
            base.Dispose(disposing);
        }

        private bool IsValidNpcIndex(int idx)
        {
            return idx > 0 && idx < Main.maxNPCs && idx < Main.npc.Length;
        }

        private int SpawnTrueEyeAt(Vector2 worldPos)
        {
            int newIdx = NPC.NewNPC(
                new EntitySource_SpawnNPC(),
                (int)worldPos.X,
                (int)worldPos.Y,
                NPCID.MoonLordFreeEye,
                0
            );

            if (IsValidNpcIndex(newIdx))
            {
                NPC eye = Main.npc[newIdx];
                if (eye != null)
                {
                    eye.position.X = worldPos.X - eye.width * 0.5f;
                    eye.position.Y = worldPos.Y - eye.height * 0.5f;
                    eye.velocity = Vector2.Zero;
                    eye.noGravity = true;
                    eye.noTileCollide = true;
                    eye.dontTakeDamage = true;
                    eye.netUpdate = true;

                    _managedTrueEyes.Add(newIdx);
                    NetMessage.SendData((int)PacketTypes.NpcUpdate, -1, -1, null, newIdx);
                    return newIdx;
                }
            }

            return -1;
        }

        private void OnNpcKilled(NpcKilledEventArgs args)
        {
            if (args.npc == null) return;

            if (args.npc.type == NPCID.EyeofCthulhu && _bossStates.TryGetValue(args.npc.whoAmI, out BossState state))
            {
                CleanupBossSummons(state);
                _bossStates.Remove(args.npc.whoAmI);
            }
            else
            {
                _managedTrueEyes.Remove(args.npc.whoAmI);
            }
        }

        private void OnNpcStrike(NpcStrikeEventArgs args)
        {
            if (args.Npc == null || !args.Npc.active) return;

            if (_managedTrueEyes.Contains(args.Npc.whoAmI))
            {
                args.Handled = true;
                return;
            }

            if (args.Npc.type == NPCID.EyeofCthulhu &&
                _bossStates.TryGetValue(args.Npc.whoAmI, out BossState state) &&
                state.IsTransforming)
            {
                args.Damage = 0;
            }
        }

        private void UpdateManagedTrueEyes()
        {
            List<int> toRemove = new List<int>();
            foreach (int eyeIdx in _managedTrueEyes)
            {
                if (!IsValidNpcIndex(eyeIdx))
                {
                    toRemove.Add(eyeIdx);
                    continue;
                }

                NPC eye = Main.npc[eyeIdx];
                if (eye == null || !eye.active)
                {
                    toRemove.Add(eyeIdx);
                    continue;
                }

                eye.dontTakeDamage = true;
                eye.noGravity = true;
                eye.noTileCollide = true;
                eye.velocity = Vector2.Zero;
            }

            foreach (int idx in toRemove)
            {
                _managedTrueEyes.Remove(idx);
            }
        }

        private void UpdateBoss(NPC npc)
        {
            int whoAmI = npc.whoAmI;

            if (!npc.active)
            {
                if (_bossStates.TryGetValue(whoAmI, out BossState deadState))
                {
                    CleanupBossSummons(deadState);
                    _bossStates.Remove(whoAmI);
                }
                return;
            }

            if (!_bossStates.TryGetValue(whoAmI, out BossState state))
            {
                state = new BossState();
                _bossStates[whoAmI] = state;
            }

            if (!state.MaxHpSet)
            {
                state.MaxHpSet = true;
                npc.lifeMax = 10429;
                npc.life = 10429;
                npc.netUpdate = true;
                NetMessage.SendData((int)PacketTypes.NpcUpdate, -1, -1, null, whoAmI);
            }

            bool transformSignal = (npc.ai[0] == 1f || npc.ai[0] == 2f || npc.ai[0] >= 3f || npc.life <= npc.lifeMax / 2);

            if (!state.Phase2Completed && (npc.ai[0] == 1f || npc.ai[0] == 2f))
            {
                state.SawTransform = true;
                if (!state.IsTransforming)
                {
                    state.IsTransforming = true;
                    npc.dontTakeDamage = true;
                    npc.netUpdate = true;
                    NetMessage.SendData((int)PacketTypes.NpcUpdate, -1, -1, null, whoAmI);
                }
            }
            else if (!state.Phase2Completed && (npc.ai[0] >= 3f || (state.SawTransform && npc.life < npc.lifeMax) || (transformSignal && npc.life <= npc.lifeMax / 2)))
            {
                state.IsTransforming = false;
                state.Phase2Completed = true;

                npc.dontTakeDamage = false;
                npc.lifeMax = 10429;
                npc.life = npc.lifeMax;
                npc.netUpdate = true;
                NetMessage.SendData((int)PacketTypes.NpcUpdate, -1, -1, null, whoAmI);

                TSPlayer.All.SendMessage("Phase 2 Active: Summoning True Eyes!", new Color(120, 220, 255));
                SyncAndPositionTrueEyes(state);
            }

            if (!state.Phase3Triggered && state.Phase2Completed && npc.life <= npc.lifeMax / 10)
            {
                state.Phase3Triggered = true;
                state.Phase3Timer = 0;
                state.IsDashingAtPlayer = false;
                state.DashStateTimer = 0;

                npc.dontTakeDamage = false;
                npc.netUpdate = true;
                NetMessage.SendData((int)PacketTypes.NpcUpdate, -1, -1, null, whoAmI);

                TSPlayer.All.SendMessage("YOU SHOULD BURN IN HELL, KID.", new Color(255, 60, 60));

                CleanupPlayerTrueEyes(state);

                Player anchorPlayer = GetFocusPlayer(npc.Center);
                state.ArenaCenter = (anchorPlayer != null) ? anchorPlayer.Center : npc.Center;

                PullAndTrapPlayersInCircle(state.ArenaCenter);
                UpdateBossPhase3Movement(npc, state);
                SpawnCircleTrueEyes(state);
            }

            if (state.Phase3Triggered)
            {
                UpdateBossPhase3Movement(npc, state);
                PullAndTrapPlayersInCircle(state.ArenaCenter);
                UpdatePhase3CircleAndLasers(npc, state);
            }
            else if (state.Phase2Completed)
            {
                state.Phase2Timer++;
                SyncAndPositionTrueEyes(state);

                if (state.Phase2Timer % 600 == 0)
                {
                    SpawnSpheresFromTrueEyes(state);
                }
            }
        }

        private void UpdateBossPhase3Movement(NPC boss, BossState state)
        {
            Player targetPlayer = GetFocusPlayer(boss.Center);
            state.DashStateTimer++;

            if (!state.IsDashingAtPlayer)
            {
                Vector2 hoverAnchor = (targetPlayer != null)
                    ? Vector2.Lerp(state.ArenaCenter, targetPlayer.Center, 0.35f)
                    : state.ArenaCenter;
                Vector2 desiredBossCenter = hoverAnchor + new Vector2(0f, -220f);

                Vector2 toHover = desiredBossCenter - boss.Center;
                boss.velocity = toHover * 0.14f;

                Vector2 aimPos = (targetPlayer != null) ? targetPlayer.Center : state.ArenaCenter;
                Vector2 toAim = aimPos - boss.Center;
                if (toAim.LengthSquared() > 0.001f)
                {
                    boss.rotation = toAim.ToRotation() - MathHelper.PiOver2;
                    boss.direction = (aimPos.X >= boss.Center.X) ? 1 : -1;
                }

                if (state.DashStateTimer >= BossHoverTicks)
                {
                    state.IsDashingAtPlayer = true;
                    state.DashStateTimer = 0;

                    Vector2 dashTarget = (targetPlayer != null) ? targetPlayer.Center : state.ArenaCenter;
                    Vector2 dir = dashTarget - boss.Center;
                    if (dir.LengthSquared() < 0.001f)
                    {
                        dir = Vector2.UnitY;
                    }
                    else
                    {
                        dir.Normalize();
                    }

                    state.DashVelocity = dir * BossDashSpeed;
                    boss.velocity = state.DashVelocity;
                    boss.rotation = dir.ToRotation() - MathHelper.PiOver2;
                    boss.direction = (dir.X >= 0f) ? 1 : -1;
                    boss.netUpdate = true;
                    NetMessage.SendData((int)PacketTypes.NpcUpdate, -1, -1, null, boss.whoAmI);
                }
                else if (state.DashStateTimer % 8 == 0)
                {
                    boss.netUpdate = true;
                    NetMessage.SendData((int)PacketTypes.NpcUpdate, -1, -1, null, boss.whoAmI);
                }
            }
            else
            {
                boss.velocity = state.DashVelocity;
                if (state.DashVelocity.LengthSquared() > 0.001f)
                {
                    boss.rotation = state.DashVelocity.ToRotation() - MathHelper.PiOver2;
                    boss.direction = (state.DashVelocity.X >= 0f) ? 1 : -1;
                }

                if (state.DashStateTimer % 4 == 0)
                {
                    boss.netUpdate = true;
                    NetMessage.SendData((int)PacketTypes.NpcUpdate, -1, -1, null, boss.whoAmI);
                }

                if (state.DashStateTimer >= BossDashTicks)
                {
                    state.IsDashingAtPlayer = false;
                    state.DashStateTimer = 0;
                    boss.velocity *= 0.35f;
                    boss.netUpdate = true;
                    NetMessage.SendData((int)PacketTypes.NpcUpdate, -1, -1, null, boss.whoAmI);
                }
            }
        }

        private Player GetFocusPlayer(Vector2 fromPos)
        {
            Player nearest = null;
            float bestDistSq = float.MaxValue;

            for (int i = 0; i < Main.maxPlayers; i++)
            {
                Player p = Main.player[i];
                if (p != null && p.active && !p.dead)
                {
                    float distSq = Vector2.DistanceSquared(fromPos, p.Center);
                    if (distSq < bestDistSq)
                    {
                        bestDistSq = distSq;
                        nearest = p;
                    }
                }
            }
            return nearest;
        }

        private void PullAndTrapPlayersInCircle(Vector2 center)
        {
            for (int i = 0; i < Main.maxPlayers; i++)
            {
                Player p = Main.player[i];
                if (p == null || !p.active || p.dead) continue;

                Vector2 offset = p.Center - center;
                float dist = offset.Length();

                if (dist > ArenaMaxRadius)
                {
                    Vector2 dir = (dist > 0.001f) ? (offset / dist) : Vector2.UnitY;
                    Vector2 clampedCenter = center + dir * ArenaMaxRadius;

                    p.Center = clampedCenter;
                    p.velocity = Vector2.Zero;
                    p.fallStart = (int)(p.position.Y / 16f);

                    TSPlayer tsPlayer = TShock.Players[i];
                    if (tsPlayer != null && tsPlayer.Active)
                    {
                        tsPlayer.Teleport(p.position.X, p.position.Y, 1);
                    }
                }
            }
        }

        private bool HasActiveLasers(BossState state)
        {
            for (int i = state.ActiveLasers.Count - 1; i >= 0; i--)
            {
                int projIdx = state.ActiveLasers[i];
                if (projIdx < 0 || projIdx >= Main.maxProjectiles)
                {
                    state.ActiveLasers.RemoveAt(i);
                    continue;
                }

                Projectile proj = Main.projectile[projIdx];
                if (proj == null || !proj.active || proj.type != ProjectileID.PhantasmalDeathray || proj.timeLeft <= 0)
                {
                    state.ActiveLasers.RemoveAt(i);
                }
            }

            return state.ActiveLasers.Count > 0;
        }

        private void SpawnCircleTrueEyes(BossState state)
        {
            state.CircleTrueEyes.Clear();

            for (int i = 0; i < CircleEyeCount; i++)
            {
                float angle = (MathHelper.TwoPi / CircleEyeCount) * i;
                Vector2 offset = new Vector2((float)Math.Cos(angle), (float)Math.Sin(angle)) * CircleRadius;
                Vector2 spawnPos = state.ArenaCenter + offset;

                int newIdx = SpawnTrueEyeAt(spawnPos);
                if (IsValidNpcIndex(newIdx))
                {
                    state.CircleTrueEyes.Add(newIdx);
                }
            }
        }

        private void UpdatePhase3CircleAndLasers(NPC boss, BossState state)
        {
            state.Phase3Timer++;
            state.CircleAngleOffset += 0.015f;

            for (int i = state.CircleTrueEyes.Count - 1; i >= 0; i--)
            {
                int eyeIdx = state.CircleTrueEyes[i];
                if (!IsValidNpcIndex(eyeIdx) || Main.npc[eyeIdx] == null || !Main.npc[eyeIdx].active || Main.npc[eyeIdx].type != NPCID.MoonLordFreeEye)
                {
                    _managedTrueEyes.Remove(eyeIdx);
                    state.CircleTrueEyes.RemoveAt(i);
                }
            }

            if (state.CircleTrueEyes.Count == 0)
            {
                SpawnCircleTrueEyes(state);
            }

            int count = state.CircleTrueEyes.Count;

            int sweepInterval = 180;
            int stepDelay = 6;
            int activeShooterIndex = -1;

            int cyclePos = state.Phase3Timer % sweepInterval;
            if (cyclePos < count * stepDelay && cyclePos % stepDelay == 0)
            {
                activeShooterIndex = cyclePos / stepDelay;
            }

            for (int i = 0; i < count; i++)
            {
                int eyeIdx = state.CircleTrueEyes[i];
                if (!IsValidNpcIndex(eyeIdx)) continue;
                NPC eye = Main.npc[eyeIdx];
                if (eye == null || !eye.active) continue;

                float angle = state.CircleAngleOffset + (MathHelper.TwoPi / count) * i;
                Vector2 outwardDir = new Vector2((float)Math.Cos(angle), (float)Math.Sin(angle));
                Vector2 inwardDir = -outwardDir;

                eye.Center = state.ArenaCenter + outwardDir * CircleRadius;
                eye.velocity = Vector2.Zero;
                eye.dontTakeDamage = true;
                eye.rotation = inwardDir.ToRotation();
                eye.netUpdate = true;
                NetMessage.SendData((int)PacketTypes.NpcUpdate, -1, -1, null, eyeIdx);

                if (i == activeShooterIndex)
                {
                    Vector2 beamVel = inwardDir * 20f;
                    int projIdx = Projectile.NewProjectile(
                        Projectile.GetNoneSource(),
                        eye.Center,
                        beamVel,
                        ProjectileID.PhantasmalDeathray,
                        60,
                        2f,
                        255
                    );

                    if (projIdx >= 0 && projIdx < Main.maxProjectiles)
                    {
                        Projectile proj = Main.projectile[projIdx];
                        proj.friendly = false;
                        proj.hostile = true;
                        proj.timeLeft = LaserDurationTicks;
                        state.ActiveLasers.Add(projIdx);
                        NetMessage.SendData((int)PacketTypes.ProjectileNew, -1, -1, null, projIdx);
                    }
                }
            }

            if (boss.dontTakeDamage)
            {
                boss.dontTakeDamage = false;
                boss.netUpdate = true;
                NetMessage.SendData((int)PacketTypes.NpcUpdate, -1, -1, null, boss.whoAmI);
            }
        }

        private void OnGameUpdate(EventArgs args)
        {
            UpdateManagedTrueEyes();

            for (int i = 0; i < Main.maxNPCs; i++)
            {
                NPC npc = Main.npc[i];
                if (npc != null && npc.type == NPCID.EyeofCthulhu)
                {
                    UpdateBoss(npc);
                }
            }

            for (int i = _activeSpheres.Count - 1; i >= 0; i--)
            {
                SphereTask task = _activeSpheres[i];
                if (task.ProjIndex < 0 || task.ProjIndex >= Main.maxProjectiles)
                {
                    _activeSpheres.RemoveAt(i);
                    continue;
                }

                Projectile proj = Main.projectile[task.ProjIndex];
                if (proj == null || !proj.active || proj.type != ProjectileID.PhantasmalSphere)
                {
                    _activeSpheres.RemoveAt(i);
                    continue;
                }

                task.Timer++;

                if (!task.Launched)
                {
                    if (proj.timeLeft < 60)
                    {
                        proj.timeLeft = 360;
                    }

                    Player target = (task.TargetPlayerIndex >= 0 && task.TargetPlayerIndex < Main.maxPlayers)
                        ? Main.player[task.TargetPlayerIndex]
                        : null;

                    if (task.Timer < SphereFollowTicks)
                    {
                        if (target != null && target.active && !target.dead)
                        {
                            Vector2 desiredPos = target.Center + new Vector2(0f, -110f);
                            Vector2 toDesired = desiredPos - proj.Center;
                            Vector2 desiredVel = toDesired * SphereFollowLerp;
                            proj.velocity = Vector2.Lerp(proj.velocity, desiredVel, 0.25f);
                        }
                        else
                        {
                            proj.velocity = Vector2.Lerp(proj.velocity, Vector2.Zero, 0.2f);
                        }

                        if (task.Timer % 20 == 0)
                        {
                            proj.netUpdate = true;
                            NetMessage.SendData((int)PacketTypes.ProjectileNew, -1, -1, null, proj.whoAmI);
                        }
                    }
                    else
                    {
                        task.Launched = true;
                        Vector2 targetPos = (target != null && target.active && !target.dead)
                            ? target.Center
                            : (proj.Center + new Vector2(0f, 300f));

                        Vector2 dir = targetPos - proj.Center;
                        if (dir.LengthSquared() < 0.001f)
                        {
                            dir = Vector2.UnitY;
                        }
                        else
                        {
                            dir.Normalize();
                        }

                        proj.velocity = dir * SphereDashSpeed;
                        proj.netUpdate = true;
                        NetMessage.SendData((int)PacketTypes.ProjectileNew, -1, -1, null, proj.whoAmI);
                        _activeSpheres.RemoveAt(i);
                    }
                }
            }
        }

        private void SyncAndPositionTrueEyes(BossState state)
        {
            for (int pIdx = 0; pIdx < Main.maxPlayers; pIdx++)
            {
                Player p = Main.player[pIdx];
                bool validPlayer = (p != null && p.active && !p.dead);

                if (state.PlayerTrueEyes.TryGetValue(pIdx, out int eyeIdx))
                {
                    NPC eye = IsValidNpcIndex(eyeIdx) ? Main.npc[eyeIdx] : null;
                    if (!validPlayer || eye == null || !eye.active || eye.type != NPCID.MoonLordFreeEye)
                    {
                        if (eye != null && eye.active && _managedTrueEyes.Contains(eye.whoAmI))
                        {
                            eye.active = false;
                            eye.netUpdate = true;
                            NetMessage.SendData((int)PacketTypes.NpcUpdate, -1, -1, null, eye.whoAmI);
                        }
                        if (eyeIdx >= 0) _managedTrueEyes.Remove(eyeIdx);
                        state.PlayerTrueEyes.Remove(pIdx);
                    }
                    else
                    {
                        eye.Center = p.Center + new Vector2(0f, -120f);
                        eye.velocity = Vector2.Zero;
                        eye.dontTakeDamage = true;
                        eye.netUpdate = true;
                        NetMessage.SendData((int)PacketTypes.NpcUpdate, -1, -1, null, eye.whoAmI);
                    }
                }

                if (validPlayer && !state.PlayerTrueEyes.ContainsKey(pIdx))
                {
                    Vector2 spawnPos = p.Center + new Vector2(0f, -120f);
                    int newIdx = SpawnTrueEyeAt(spawnPos);
                    if (IsValidNpcIndex(newIdx))
                    {
                        state.PlayerTrueEyes[pIdx] = newIdx;
                    }
                }
            }
        }

        private void SpawnSpheresFromTrueEyes(BossState state)
        {
            foreach (var kvp in state.PlayerTrueEyes)
            {
                int pIdx = kvp.Key;
                int eyeIdx = kvp.Value;

                if (!IsValidNpcIndex(eyeIdx)) continue;
                NPC eye = Main.npc[eyeIdx];
                if (eye == null || !eye.active) continue;

                int projIdx = Projectile.NewProjectile(
                    Projectile.GetNoneSource(),
                    eye.Center,
                    Vector2.Zero,
                    ProjectileID.PhantasmalSphere,
                    45,
                    2f,
                    255
                );

                if (projIdx >= 0 && projIdx < Main.maxProjectiles)
                {
                    Projectile proj = Main.projectile[projIdx];
                    proj.friendly = false;
                    proj.hostile = true;
                    proj.timeLeft = 360;
                    proj.netUpdate = true;
                    NetMessage.SendData((int)PacketTypes.ProjectileNew, -1, -1, null, projIdx);

                    _activeSpheres.Add(new SphereTask
                    {
                        ProjIndex = projIdx,
                        TargetPlayerIndex = pIdx,
                        Timer = 0,
                        Launched = false
                    });
                }
            }
        }

        private void CleanupPlayerTrueEyes(BossState state)
        {
            foreach (var kvp in state.PlayerTrueEyes)
            {
                int eyeIdx = kvp.Value;
                _managedTrueEyes.Remove(eyeIdx);
                if (IsValidNpcIndex(eyeIdx) && Main.npc[eyeIdx].active)
                {
                    Main.npc[eyeIdx].active = false;
                    Main.npc[eyeIdx].netUpdate = true;
                    NetMessage.SendData((int)PacketTypes.NpcUpdate, -1, -1, null, eyeIdx);
                }
            }
            state.PlayerTrueEyes.Clear();
        }

        private void CleanupBossSummons(BossState state)
        {
            CleanupPlayerTrueEyes(state);

            foreach (int eyeIdx in state.CircleTrueEyes)
            {
                _managedTrueEyes.Remove(eyeIdx);
                if (IsValidNpcIndex(eyeIdx) && Main.npc[eyeIdx].active)
                {
                    Main.npc[eyeIdx].active = false;
                    Main.npc[eyeIdx].netUpdate = true;
                    NetMessage.SendData((int)PacketTypes.NpcUpdate, -1, -1, null, eyeIdx);
                }
            }
            state.CircleTrueEyes.Clear();
            state.ActiveLasers.Clear();
        }
    }
}
