using System;
using System.Collections.Generic;
using UnityEngine;

namespace NdcServerCore
{
    public static class ndcAdminState
    {
        public static bool HeadshotFinisherEnabled = true;

        public static bool IsHeadshotFinisherActive()
        {
            if (!HeadshotFinisherEnabled) return false;
            if (SkyManager.IsBloodMoonVisible()) return false;
            return true;
        }
    }

    public sealed class ConsoleCmdNdcHeadshot : ConsoleCmdAbstract
    {
        public override string[] getCommands()
        {
            return new[] { "ndcheadshot" };
        }

        public override string getDescription()
        {
            return "Toggle headshot finisher: ndcheadshot on | off | status";
        }

        public override void Execute(List<string> _params, CommandSenderInfo _senderInfo)
        {
            if (_params.Count > 0)
            {
                string arg = _params[0].Trim().ToLowerInvariant();
                if (arg == "on") ndcAdminState.HeadshotFinisherEnabled = true;
                else if (arg == "off") ndcAdminState.HeadshotFinisherEnabled = false;
            }

            string state = ndcAdminState.HeadshotFinisherEnabled ? "ON" : "OFF";
            bool bm = SkyManager.IsBloodMoonVisible();
            SdtdConsole.Instance.Output("ndcheadshot=" + state + " (bloodMoonOverride=" + bm + ")");
        }
    }

    public sealed class ConsoleCmdNdcKillZombies : ConsoleCmdAbstract
    {
        public override string[] getCommands()
        {
            return new[] { "ndckillzombies" };
        }

        public override string getDescription()
        {
            return "Kill active EntityZombie entities without touching bandits, NPCs, or animals.";
        }

        public override void Execute(List<string> _params, CommandSenderInfo _senderInfo)
        {
            World world = GameManager.Instance != null ? GameManager.Instance.World : null;
            if (world == null || world.Entities == null) return;

            var targets = new List<EntityZombie>();
            List<Entity> all = world.Entities.list;
            for (int i = 0; all.Count > i; i++)
            {
                EntityZombie z = all[i] as EntityZombie;
                if (z == null || z.IsDead()) continue;
                if (z is EntityBandit) continue;
                targets.Add(z);
            }

            for (int i = 0; targets.Count > i; i++)
            {
                targets[i].Kill(DamageResponse.New(true));
            }

            SdtdConsole.Instance.Output("Killed " + targets.Count + " active zombies.");
        }
    }

    public sealed class ConsoleCmdNdcHorde : ConsoleCmdAbstract
    {
        public override string[] getCommands()
        {
            return new[] { "ndchorde" };
        }

        public override string getDescription()
        {
            return "Run 6 spawnscouts per online player plus 7 spawnwandering h waves.";
        }

        public override void Execute(List<string> _params, CommandSenderInfo _senderInfo)
        {
            World world = GameManager.Instance != null ? GameManager.Instance.World : null;
            if (world == null || world.Players == null) return;

            List<EntityPlayer> players = world.Players.list;
            int scoutsSent = 0;
            for (int p = 0; players.Count > p; p++)
            {
                EntityPlayer player = players[p];
                if (player == null || player.IsDead()) continue;
                for (int s = 0; 6 > s; s++)
                {
                    SdtdConsole.Instance.ExecuteSync("spawnscouts " + player.entityId, null);
                    scoutsSent++;
                }
            }

            for (int w = 0; 7 > w; w++)
            {
                SdtdConsole.Instance.ExecuteSync("spawnwandering h", null);
            }

            SdtdConsole.Instance.Output("ndchorde sent " + scoutsSent + " spawnscouts and 7 spawnwandering h.");
        }
    }
}
