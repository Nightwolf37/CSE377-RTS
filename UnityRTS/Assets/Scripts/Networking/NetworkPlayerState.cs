using Fusion;
using UnityEngine;
using RTS.Economy;

namespace RTS.Networking
{
    /// <summary>
    /// Photon Fusion authoritative state container for one player's economy (resources, population, tech tier).
    /// Host owns StateAuthority and pushes PlayerEconomy values into [Networked] fields.
    /// Clients mirror [Networked] values into their local PlayerEconomy instance for HUD and validation previews.
    /// </summary>
    public class NetworkPlayerState : NetworkBehaviour
    {
        [Networked] public int PlayerSlot { get; set; }
        [Networked] public PlayerRef OwnerRef { get; set; }
        [Networked] public int Wood { get; set; }
        [Networked] public int Iron { get; set; }
        [Networked] public int Food { get; set; }
        [Networked] public int Gold { get; set; }
        [Networked] public int CurrentPopulation { get; set; }
        [Networked] public int MaxPopulation { get; set; }
        [Networked] public int TechTier { get; set; }

        private PlayerEconomy boundEconomy;

        public PlayerEconomy Economy => boundEconomy;

        public void ConfigureOnHost(int slot, PlayerRef ownerRef, PlayerEconomy economy)
        {
            PlayerSlot = slot;
            OwnerRef = ownerRef;
            boundEconomy = economy;
            if (boundEconomy != null)
            {
                boundEconomy.SetOwnerPlayerId(slot);
                PushFromEconomy();
            }
        }

        public override void Spawned()
        {
            EnsureEconomyBound();

            if (HasStateAuthority)
            {
                PushFromEconomy();
            }
            else
            {
                PullToEconomy();
            }

            RtsNetworkSession.Instance?.RegisterPlayerState(this);
        }

        public override void FixedUpdateNetwork()
        {
            if (!HasStateAuthority) return;
            EnsureEconomyBound();
            PushFromEconomy();
        }

        public override void Render()
        {
            if (HasStateAuthority) return;
            EnsureEconomyBound();
            PullToEconomy();
        }

        private void EnsureEconomyBound()
        {
            if (boundEconomy != null && boundEconomy.OwnerPlayerId == PlayerSlot) return;

            boundEconomy = PlayerEconomy.GetForPlayer(PlayerSlot);
            if (boundEconomy == null)
            {
                var go = new GameObject($"PlayerEconomy_P{PlayerSlot}");
                boundEconomy = go.AddComponent<PlayerEconomy>();
                boundEconomy.SetOwnerPlayerId(PlayerSlot);
            }
            else if (boundEconomy.OwnerPlayerId != PlayerSlot)
            {
                // Avoid hijacking another slot's economy if slot 0 was returned as fallback
                var go = new GameObject($"PlayerEconomy_P{PlayerSlot}");
                boundEconomy = go.AddComponent<PlayerEconomy>();
                boundEconomy.SetOwnerPlayerId(PlayerSlot);
            }
        }

        private void PushFromEconomy()
        {
            if (boundEconomy == null) return;
            Wood = boundEconomy.GetResource(ResourceType.Wood);
            Iron = boundEconomy.GetResource(ResourceType.Iron);
            Food = boundEconomy.GetResource(ResourceType.Food);
            Gold = boundEconomy.GetResource(ResourceType.Gold);
            CurrentPopulation = boundEconomy.CurrentPopulation;
            MaxPopulation = boundEconomy.MaxPopulation;
            TechTier = boundEconomy.TechTier;
        }

        private void PullToEconomy()
        {
            if (boundEconomy == null) return;
            boundEconomy.ApplyNetworkSnapshot(Wood, Iron, Food, Gold, CurrentPopulation, MaxPopulation, TechTier);
        }
    }
}
