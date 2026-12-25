// SPDX-FileCopyrightText: HollowKnight.MultiWorld contributors
// SPDX-License-Identifier: GPL-3.0-only
//
// Adapted from ItemSyncMod/SyncFeatures/VanillaItems.cs:
// https://github.com/Shadudev/HollowKnight.MultiWorld/blob/master/ItemSyncMod/SyncFeatures/VanillaItems.cs
// Adaptation recorded on 2026-12-22 and updated on 2026-12-23 by the HKMP.ItemSync contributors.
// Placement construction was adapted to read the local vanilla item catalog.
// Originally licensed under LGPL 2.1. This copy is distributed under GPLv3
// under the option in section 3 of LGPL 2.1. See LICENSE.txt at the project root.

using ItemChanger;
using ItemChanger.Placements;
using ItemChanger.Tags;
using System;
using System.Collections.Generic;
using System.Linq;

namespace HkmpItemSync.Sync
{

    internal class VanillaItems
    {
        private static readonly int[] slyMaskShardsCosts = new int[] { 150, 500, 800, 1500 };
        private static readonly int[] slyVesselFragmentsCosts = new int[] { 550, 900 };
        private static readonly int[] salubraNotchCosts = new int[] { 120, 500, 900, 1400 };
        private static readonly int[] salubraRequiredCharms = new int[] { 5, 10, 18, 25 };

        private static int s_slyShellFrag, s_slyVesselFrag, s_salubraNotch;
        internal static void ResetCounters()
        {
            s_slyShellFrag = s_slyVesselFrag = s_salubraNotch = 0;
        }

        internal static List<AbstractPlacement> BuildVanillaPlacements(
            IEnumerable<(string location, string item)> vanilla,
            out int unresolvedLocations,
            out int unresolvedItems)
        {
            ResetCounters();
            unresolvedLocations = 0;
            unresolvedItems = 0;
            var result = new List<AbstractPlacement>();
            if (vanilla == null) return result;

            foreach (var locationGroup in vanilla.Where(entry => !string.IsNullOrWhiteSpace(entry.location))
                .GroupBy(entry => entry.location, StringComparer.Ordinal))
            {
                var location = Finder.GetLocation(locationGroup.Key);
                var placement = location == null ? null : location.Wrap();
                if (placement == null)
                {
                    unresolvedLocations++;
                    continue;
                }
                if (IsStartLocation(placement)) continue;

                foreach (var entry in locationGroup)
                {
                    var item = Finder.GetItem(entry.item);
                    if (item == null)
                    {
                        unresolvedItems++;
                        continue;
                    }
                    placement.Add(item);
                    OptionalAddItemCost(item, placement);
                    item.GetOrAddTag<CompletionWeightTag>().Weight = 0;
                }

                if (placement.Items.Count > 0) result.Add(placement);
            }

            return result;
        }

        private static bool IsStartLocation(AbstractPlacement placement)
        {
            return placement is IPrimaryLocationPlacement locpmt &&
                locpmt.Location is ItemChanger.Locations.StartLocation;
        }

        private static bool IsSlyShop(AbstractPlacement placement)
        {
            return placement != null &&
                (placement.Name == "Sly" || placement.Name == "Sly_(Key)");
        }

        private static void OptionalAddItemCost(AbstractItem item, AbstractPlacement placement)
        {
            int geoCost = 0, essenceCost = 0, grubCost = 0;
            Cost additionalCosts = null;

            switch (item.name)
            {

                case ItemNames.Mask_Shard when IsSlyShop(placement):
                    geoCost = slyMaskShardsCosts[Math.Min(s_slyShellFrag, slyMaskShardsCosts.Length - 1)];
                    s_slyShellFrag++;
                    switch (s_slyShellFrag)
                    {
                        case 1:
                            item.AddTag<SetIBoolOnGiveTag>().Bool = new PDBool(nameof(PlayerData.slyShellFrag1));
                            break;
                        case 2:
                            item.AddTag<SetIBoolOnGiveTag>().Bool = new PDBool(nameof(PlayerData.slyShellFrag2));
                            item.AddTag<PDBoolShopReqTag>().fieldName = nameof(PlayerData.slyShellFrag1);
                            break;
                        case 3:
                            item.AddTag<SetIBoolOnGiveTag>().Bool = new PDBool(nameof(PlayerData.slyShellFrag3));
                            item.AddTag<PDBoolShopReqTag>().fieldName = nameof(PlayerData.slyShellFrag2);
                            item.AddTag<PDBoolShopReqTag>().fieldName = nameof(PlayerData.gaveSlykey);
                            break;
                        case 4:
                            item.AddTag<SetIBoolOnGiveTag>().Bool = new PDBool(nameof(PlayerData.slyShellFrag4));
                            item.AddTag<PDBoolShopReqTag>().fieldName = nameof(PlayerData.slyShellFrag3);
                            item.AddTag<PDBoolShopReqTag>().fieldName = nameof(PlayerData.gaveSlykey);
                            break;
                    }
                    break;
                case ItemNames.Vessel_Fragment when IsSlyShop(placement):
                    geoCost = slyVesselFragmentsCosts[Math.Min(s_slyVesselFrag, slyVesselFragmentsCosts.Length - 1)];
                    s_slyVesselFrag++;
                    switch (s_slyVesselFrag)
                    {
                        case 1:
                            item.AddTag<SetIBoolOnGiveTag>().Bool = new PDBool(nameof(PlayerData.slyVesselFrag1));
                            break;
                        case 2:
                            item.AddTag<SetIBoolOnGiveTag>().Bool = new PDBool(nameof(PlayerData.slyVesselFrag2));
                            item.AddTag<PDBoolShopReqTag>().fieldName = nameof(PlayerData.slyVesselFrag1);
                            item.AddTag<PDBoolShopReqTag>().fieldName = nameof(PlayerData.gaveSlykey);
                            break;
                    }
                    break;
                case ItemNames.Elegant_Key when placement.Name == "Sly_(Key)":
                    item.AddTag<PDBoolShopReqTag>().fieldName = nameof(PlayerData.gaveSlykey);
                    geoCost = 800; break;
                case ItemNames.Lumafly_Lantern:
                    geoCost = 1800; break;
                case ItemNames.Gathering_Swarm:
                    geoCost = 300; break;
                case ItemNames.Stalwart_Shell:
                    geoCost = 200; break;
                case ItemNames.Heavy_Blow when placement.Name == "Sly_(Key)":
                    item.AddTag<PDBoolShopReqTag>().fieldName = nameof(PlayerData.gaveSlykey);
                    geoCost = 350; break;
                case ItemNames.Sprintmaster when placement.Name == "Sly_(Key)":
                    item.AddTag<PDBoolShopReqTag>().fieldName = nameof(PlayerData.gaveSlykey);
                    geoCost = 400; break;
                case ItemNames.Rancid_Egg when placement.Name == "Sly":
                    item.AddTag<SetIBoolOnGiveTag>().Bool = new PDBool(nameof(PlayerData.slyRancidEgg));
                    geoCost = 60; break;
                case ItemNames.Simple_Key when placement.Name == "Sly":
                    item.AddTag<SetIBoolOnGiveTag>().Bool = new PDBool(nameof(PlayerData.slySimpleKey));
                    geoCost = 950; break;

                case ItemNames.Fragile_Heart:
                    geoCost = 350; break;
                case ItemNames.Fragile_Greed:
                    geoCost = 250; break;
                case ItemNames.Fragile_Strength:
                    geoCost = 600; break;
                case ItemNames.Fragile_Heart_Repair:
                    item.AddTag<PDBoolShopRemoveTag>().fieldName = nameof(PlayerData.fragileHealth_unbreakable);
                    item.AddTag<PDBoolShopReqTag>().fieldName = nameof(PlayerData.brokenCharm_23);
                    geoCost = 200; break;
                case ItemNames.Fragile_Greed_Repair:
                    item.AddTag<PDBoolShopRemoveTag>().fieldName = nameof(PlayerData.fragileGreed_unbreakable);
                    item.AddTag<PDBoolShopReqTag>().fieldName = nameof(PlayerData.brokenCharm_24);
                    geoCost = 150; break;
                case ItemNames.Fragile_Strength_Repair:
                    item.AddTag<PDBoolShopRemoveTag>().fieldName = nameof(PlayerData.fragileStrength_unbreakable);
                    item.AddTag<PDBoolShopReqTag>().fieldName = nameof(PlayerData.brokenCharm_25);
                    geoCost = 350; break;

                case ItemNames.Lifeblood_Heart:
                    geoCost = 250; break;
                case ItemNames.Longnail:
                    geoCost = 300; break;
                case ItemNames.Steady_Body:
                    geoCost = 120; break;
                case ItemNames.Shaman_Stone:
                    geoCost = 220; break;
                case ItemNames.Quick_Focus:
                    geoCost = 800; break;
                case ItemNames.Charm_Notch when placement.Name == "Salubra":
                    geoCost = salubraNotchCosts[Math.Min(s_salubraNotch, salubraNotchCosts.Length - 1)];
                    int requiredCharms = salubraRequiredCharms[Math.Min(s_salubraNotch, salubraRequiredCharms.Length - 1)];
                    additionalCosts = new PDIntCost(requiredCharms, nameof(PlayerData.charmsOwned), $"Requires {requiredCharms} charms");
                    s_salubraNotch++;
                    switch (s_salubraNotch)
                    {
                        case 1:
                            item.AddTag<SetIBoolOnGiveTag>().Bool = new PDBool(nameof(PlayerData.salubraNotch1));
                            break;
                        case 2:
                            item.AddTag<SetIBoolOnGiveTag>().Bool = new PDBool(nameof(PlayerData.salubraNotch2));
                            break;
                        case 3:
                            item.AddTag<SetIBoolOnGiveTag>().Bool = new PDBool(nameof(PlayerData.salubraNotch3));
                            break;
                        case 4:
                            item.AddTag<SetIBoolOnGiveTag>().Bool = new PDBool(nameof(PlayerData.salubraNotch4));
                            break;
                    }
                    break;
                case ItemNames.Salubras_Blessing:
                    item.AddTag<PDBoolShopReqTag>().fieldName = nameof(PlayerData.salubraNotch4);
                    additionalCosts = new PDIntCost(40, nameof(PlayerData.charmsOwned), "Required 40 charms");
                    geoCost = 800; break;

                case ItemNames.Wayward_Compass:
                    geoCost = 220; break;
                case ItemNames.Quill:
                    geoCost = 120; break;
                case ItemNames.Crossroads_Map when placement.Name == "Iselda":
                    item.AddTag<PDBoolShopReqTag>().fieldName = nameof(PlayerData.corn_crossroadsLeft);
                    item.AddTag<PDBoolShopRemoveTag>().fieldName = nameof(PlayerData.mapCrossroads);
                    geoCost = 40; break;
                case ItemNames.Greenpath_Map when placement.Name == "Iselda":
                    item.AddTag<PDBoolShopReqTag>().fieldName = nameof(PlayerData.corn_greenpathLeft);
                    item.AddTag<PDBoolShopRemoveTag>().fieldName = nameof(PlayerData.mapGreenpath);
                    geoCost = 80; break;
                case ItemNames.Fog_Canyon_Map when placement.Name == "Iselda":
                    item.AddTag<PDBoolShopReqTag>().fieldName = nameof(PlayerData.corn_fogCanyonLeft);
                    item.AddTag<PDBoolShopRemoveTag>().fieldName = nameof(PlayerData.mapFogCanyon);
                    geoCost = 200; break;
                case ItemNames.Fungal_Wastes_Map when placement.Name == "Iselda":
                    item.AddTag<PDBoolShopReqTag>().fieldName = nameof(PlayerData.corn_fungalWastesLeft);
                    item.AddTag<PDBoolShopRemoveTag>().fieldName = nameof(PlayerData.mapFungalWastes);
                    geoCost = 100; break;
                case ItemNames.City_of_Tears_Map when placement.Name == "Iselda":
                    item.AddTag<PDBoolShopReqTag>().fieldName = nameof(PlayerData.corn_cityLeft);
                    item.AddTag<PDBoolShopRemoveTag>().fieldName = nameof(PlayerData.mapCity);
                    geoCost = 120; break;
                case ItemNames.Royal_Waterways_Map when placement.Name == "Iselda":
                    item.AddTag<PDBoolShopReqTag>().fieldName = nameof(PlayerData.corn_waterwaysLeft);
                    item.AddTag<PDBoolShopRemoveTag>().fieldName = nameof(PlayerData.mapWaterways);
                    geoCost = 100; break;
                case ItemNames.Crystal_Peak_Map when placement.Name == "Iselda":
                    item.AddTag<PDBoolShopReqTag>().fieldName = nameof(PlayerData.corn_minesLeft);
                    item.AddTag<PDBoolShopRemoveTag>().fieldName = nameof(PlayerData.mapMines);
                    geoCost = 150; break;
                case ItemNames.Resting_Grounds_Map when placement.Name == "Iselda":
                    item.AddTag<PDBoolShopReqTag>().fieldName = nameof(PlayerData.visitedRestingGrounds);
                    item.AddTag<PDBoolShopRemoveTag>().fieldName = nameof(PlayerData.mapRestingGrounds);
                    geoCost = 75; break;
                case ItemNames.Howling_Cliffs_Map when placement.Name == "Iselda":
                    item.AddTag<PDBoolShopReqTag>().fieldName = nameof(PlayerData.corn_cliffsLeft);
                    item.AddTag<PDBoolShopRemoveTag>().fieldName = nameof(PlayerData.mapCliffs);
                    geoCost = 100; break;
                case ItemNames.Deepnest_Map when placement.Name == "Iselda":
                    item.AddTag<PDBoolShopReqTag>().fieldName = nameof(PlayerData.corn_deepnestLeft);
                    item.AddTag<PDBoolShopRemoveTag>().fieldName = nameof(PlayerData.mapDeepnest);
                    geoCost = 50; break;
                case ItemNames.Kingdoms_Edge_Map when placement.Name == "Iselda":
                    item.AddTag<PDBoolShopReqTag>().fieldName = nameof(PlayerData.corn_outskirtsLeft);
                    item.AddTag<PDBoolShopRemoveTag>().fieldName = nameof(PlayerData.mapOutskirts);
                    geoCost = 150; break;
                case ItemNames.Queens_Gardens_Map when placement.Name == "Iselda":
                    item.AddTag<PDBoolShopReqTag>().fieldName = nameof(PlayerData.corn_royalGardensLeft);
                    item.AddTag<PDBoolShopRemoveTag>().fieldName = nameof(PlayerData.mapRoyalGardens);
                    geoCost = 200; break;
                case ItemNames.Ancient_Basin_Map when placement.Name == "Iselda":
                    item.AddTag<PDBoolShopReqTag>().fieldName = nameof(PlayerData.corn_abyssLeft);
                    item.AddTag<PDBoolShopRemoveTag>().fieldName = nameof(PlayerData.mapAbyss);
                    geoCost = 150; break;

                case ItemNames.Bench_Pin:
                case ItemNames.Cocoon_Pin:
                case ItemNames.Vendor_Pin:
                case ItemNames.Hot_Spring_Pin:
                case ItemNames.Scarab_Marker:
                case ItemNames.Shell_Marker:
                    geoCost = 100; break;
                case ItemNames.Stag_Station_Pin:
                    item.AddTag<PDBoolShopReqTag>().fieldName = nameof(PlayerData.metStag);
                    geoCost = 100; break;
                case ItemNames.Tram_Pin:
                    item.AddTag<PDBoolShopReqTag>().fieldName = nameof(PlayerData.hasTramPass);
                    geoCost = 100; break;
                case ItemNames.Token_Marker:
                    item.AddTag<PDBoolShopReqTag>().fieldName = nameof(PlayerData.hasDash);
                    geoCost = 100; break;
                case ItemNames.Whispering_Root_Pin:
                    item.AddTag<PDBoolShopReqTag>().fieldName = nameof(PlayerData.hasDreamNail);
                    geoCost = 150; break;
                case ItemNames.Warriors_Grave_Pin:
                    item.AddTag<PDBoolShopReqTag>().fieldName = nameof(PlayerData.hasDreamNail);
                    geoCost = 180; break;
                case ItemNames.Gleaming_Marker:
                    item.AddTag<PDBoolShopReqTag>().fieldName = nameof(PlayerData.hasDash);
                    geoCost = 210; break;

                case ItemNames.Unbreakable_Heart:
                    if (placement is ISingleCostPlacement singleCost12000) singleCost12000.Cost = Cost.NewGeoCost(12000); break;
                case ItemNames.Unbreakable_Greed:
                    if (placement is ISingleCostPlacement singleCost9000) singleCost9000.Cost = Cost.NewGeoCost(9000); break;
                case ItemNames.Unbreakable_Strength:
                    if (placement is ISingleCostPlacement singleCost15000) singleCost15000.Cost = Cost.NewGeoCost(15000); break;

                case ItemNames.Crossroads_Stag:
                    if (placement is ISingleCostPlacement singleCost50) singleCost50.Cost = Cost.NewGeoCost(50); break;
                case ItemNames.Greenpath_Stag:
                    if (placement is ISingleCostPlacement singleCost140) singleCost140.Cost = Cost.NewGeoCost(140); break;
                case ItemNames.Queens_Station_Stag:
                    if (placement is ISingleCostPlacement singleCost120) singleCost120.Cost = Cost.NewGeoCost(120); break;
                case ItemNames.Queens_Gardens_Stag:
                    if (placement is ISingleCostPlacement singleCost200) singleCost200.Cost = Cost.NewGeoCost(200); break;
                case ItemNames.City_Storerooms_Stag:
                    if (placement is ISingleCostPlacement singleCost200B) singleCost200B.Cost = Cost.NewGeoCost(200); break;
                case ItemNames.Kings_Station_Stag:
                    if (placement is ISingleCostPlacement singleCost300) singleCost300.Cost = Cost.NewGeoCost(300); break;
                case ItemNames.Distant_Village_Stag:
                    if (placement is ISingleCostPlacement singleCost250) singleCost250.Cost = Cost.NewGeoCost(250); break;
                case ItemNames.Hidden_Station_Stag:
                    if (placement is ISingleCostPlacement singleCost300B) singleCost300B.Cost = Cost.NewGeoCost(300); break;

                case ItemNames.Hallownest_Seal when placement.Name.Contains("Seer"):
                    placement.AddTag<DestroySeerRewardTag>().destroyRewards = SeerRewards.HallownestSeal;
                    essenceCost = 100; break;
                case ItemNames.Pale_Ore when placement.Name.Contains("Seer"):
                    placement.AddTag<DestroySeerRewardTag>().destroyRewards = SeerRewards.PaleOre;
                    essenceCost = 300; break;
                case ItemNames.Dream_Wielder:
                    placement.AddTag<DestroySeerRewardTag>().destroyRewards = SeerRewards.DreamWielder;
                    essenceCost = 500; break;
                case ItemNames.Vessel_Fragment when placement.Name.Contains("Seer"):
                    placement.AddTag<DestroySeerRewardTag>().destroyRewards = SeerRewards.VesselFragment;
                    essenceCost = 700; break;
                case ItemNames.Dream_Gate:
                    placement.AddTag<DestroySeerRewardTag>().destroyRewards = SeerRewards.DreamGate;
                    essenceCost = 900; break;
                case ItemNames.Arcane_Egg when placement.Name.Contains("Seer"):
                    placement.AddTag<DestroySeerRewardTag>().destroyRewards = SeerRewards.ArcaneEgg;
                    essenceCost = 1200; break;
                case ItemNames.Mask_Shard when placement.Name.Contains("Seer"):
                    placement.AddTag<DestroySeerRewardTag>().destroyRewards = SeerRewards.MaskShard;
                    essenceCost = 1500; break;
                case ItemNames.Awoken_Dream_Nail:
                    placement.AddTag<DestroySeerRewardTag>().destroyRewards = SeerRewards.AwokenDreamNail;
                    essenceCost = 1800; break;

                case ItemNames.Mask_Shard when placement.Name.Contains("Grub"):
                    placement.AddTag<DestroyGrubRewardTag>().destroyRewards |= GrubfatherRewards.MaskShard;
                    grubCost = 5; break;
                case ItemNames.Grubsong:
                    placement.AddTag<DestroyGrubRewardTag>().destroyRewards |= GrubfatherRewards.Grubsong;
                    grubCost = 10; break;
                case ItemNames.Rancid_Egg when placement.Name.Contains("Grub"):
                    placement.AddTag<DestroyGrubRewardTag>().destroyRewards |= GrubfatherRewards.RancidEgg;
                    grubCost = 16; break;
                case ItemNames.Hallownest_Seal when placement.Name.Contains("Grub"):
                    placement.AddTag<DestroyGrubRewardTag>().destroyRewards |= GrubfatherRewards.HallownestSeal;
                    grubCost = 23; break;
                case ItemNames.Pale_Ore when placement.Name.Contains("Grub"):
                    placement.AddTag<DestroyGrubRewardTag>().destroyRewards |= GrubfatherRewards.PaleOre;
                    grubCost = 31; break;
                case ItemNames.Kings_Idol when placement.Name.Contains("Grub"):
                    placement.AddTag<DestroyGrubRewardTag>().destroyRewards |= GrubfatherRewards.KingsIdol;
                    grubCost = 38; break;
                case ItemNames.Grubberflys_Elegy:
                    placement.AddTag<DestroyGrubRewardTag>().destroyRewards |= GrubfatherRewards.GrubberflysElegy;
                    grubCost = 46; break;
            }

            if (geoCost > 0)
                item.GetOrAddTag<CostTag>().Cost = Cost.NewGeoCost(geoCost) + additionalCosts;
            else if (essenceCost > 0)
                item.GetOrAddTag<CostTag>().Cost = Cost.NewEssenceCost(essenceCost) + additionalCosts;
            else if (grubCost > 0)
                item.GetOrAddTag<CostTag>().Cost = Cost.NewGrubCost(grubCost) + additionalCosts;
        }
    }
}
