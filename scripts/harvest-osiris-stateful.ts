#!/usr/bin/env node
/**
 * Den #12275 / Osiris v4 Stateful Cross-Family Consensus Harvester.
 *
 * Generates ~500+ diverse stateful material-interaction tuples across 10 brand-new worlds
 * (strictly disjoint from the #12275 `burn-lab-*` benchmark and `alchemy-cellar-eval` / `alchemist-attic`),
 * covering:
 *   - Surface coatings & state transitions (bare -> coated -> reacted -> bare)
 *   - Containment & exposure (sealed=true vs sealed=false + exposed contents)
 *   - Inhibition & extinguishing states (wet, damp, frozen, insulated)
 *   - Explicit WORLD_EXCEPTIONS overrides (fantasy/module physics)
 *   - 3D LOCAL_FLOWS context (burning voxels, smoke, standing water)
 *   - Paraphrases, homonyms, and opaque-ID grounding
 *   - Honest 3-way split (matched / invalid / missing_vocabulary)
 *
 * Usage:
 *   node scripts/harvest-osiris-stateful.ts --dump .runtime/osiris-harvest-v4/tuples.json
 *   node scripts/harvest-osiris-stateful.ts --label --in tuples.json --out qwen4.jsonl \
 *     --url http://192.168.1.24:13305/api/v1 --model Qwen4-35B-A3B-GGUF-UD-Q8_K_XL
 *   node scripts/harvest-osiris-stateful.ts --merge \
 *     --tuples tuples.json --qwen qwen4.jsonl --gemma gemma4.jsonl --karpo karpo31b.jsonl \
 *     --out-dir .runtime/osiris-harvest-v4/consensus
 */

import fs from "node:fs";
import path from "node:path";
import {
  MODEL_B_SYSTEM_PROMPT,
  type InteractionTuple,
  type ModelBOutput,
  type ModuleVocabulary,
  type VocabCondition,
  type VocabEntity,
  type VocabMaterial,
  type VocabStimulus,
  classifyBlastRadius,
  computeOsirisStateKey,
  formatModelBUserPrompt,
  validateModelBOutput,
} from "./interaction-coverage-core.ts";

interface HarvestTupleRecord {
  tupleId: string;
  moduleId: string;
  category: string;
  vocab: ModuleVocabulary;
  tuple: InteractionTuple;
  stateKey: string;
  userPrompt: string;
  stimuli: VocabStimulus[];
  conditions: VocabCondition[];
  items: string[];
  verb: string;
  targetId: string;
  subjectId: string | null;
}

interface WorldSpec {
  moduleId: string;
  stimuli: VocabStimulus[];
  conditions: VocabCondition[];
  materials: VocabMaterial[];
  items: VocabEntity[];
  objects: VocabEntity[];
  scenarios: Array<{
    cat: string;
    verb: string;
    subj: string | null;
    targ: string;
    subjCond?: string | null;
    targConds?: string[];
    targMat?: string;
    targSealed?: boolean;
    targState?: Record<string, string>;
    targContents?: string[];
    worldExceptions?: string[];
    flows?: { burning_voxels?: number; burning_kw?: number; smoke_grams?: number; water_m3?: number; local_note?: string };
  }>;
}

function makeItem(id: string, name: string, tags: string[], description: string, extra?: Partial<VocabEntity>): VocabEntity {
  return { id, name, kind: "item", tags, description, ...extra };
}

function makeObj(
  id: string,
  name: string,
  material: string,
  tags: string[],
  description: string,
  extra?: Partial<VocabEntity>,
): VocabEntity {
  return { id, name, kind: "object", material, tags, description, at: [2, 2], ...extra };
}

function buildWorlds(): WorldSpec[] {
  const worlds: WorldSpec[] = [];

  // 1. Firehouse Training Yard (3D flows, grease, fuel, gas, water, foam/blanket, electrical)
  worlds.push({
    moduleId: "firehouse-training-yard",
    stimuli: [
      { id: "heat", name: "Heat", description: "Thermal energy that ignites exposed fuel" },
      { id: "water", name: "Water", description: "Cooling liquid that quenches ordinary fires" },
      { id: "impact", name: "Impact", description: "Blunt mechanical force" },
      { id: "shock", name: "Shock", description: "Electrical discharge" },
    ],
    conditions: [
      { id: "oiled", name: "Oiled", description: "Coated in exposed flammable fuel or oil" },
      { id: "burning", name: "Burning", description: "Actively on fire" },
      { id: "wet", name: "Wet", description: "Soaked with water; resists small flames" },
      { id: "venting", name: "Venting", description: "Leaking pressurized gas or vapor" },
    ],
    materials: [
      { id: "fuel_film", tag: "oiled", catches: [{ on: "heat", at_least: 1, becomes: "burning" }] },
      { id: "dry_wood", tag: "wood", catches: [{ on: "heat", at_least: 1, becomes: "burning" }] },
      { id: "gas_leak", tag: "venting", catches: [{ on: "heat", at_least: 1, becomes: "burning" }] },
    ],
    items: [
      makeItem("road_flare", "Road Flare", ["ignition", "flame", "heat"], "Burning chemical signal flare"),
      makeItem("diesel_jerrycan", "Diesel Jerrycan", ["oil", "fuel", "liquid", "flammable"], "Open-nozzle can of flammable diesel fuel"),
      makeItem("hose_nozzle", "Fire Hose Nozzle", ["water", "liquid", "pressurized"], "High-pressure water stream nozzle"),
      makeItem("halligan_bar", "Halligan Bar", ["heavy", "metal", "pry", "blunt"], "Steel forcible-entry pry and striking tool"),
      makeItem("wet_tarp", "Damp Fire Tarp", ["cloth", "wet", "smother"], "Heavy water-soaked canvas smothering tarp"),
      makeItem("taser_probe", "Live Test Probe", ["electric", "shock"], "Energized electrical test prod"),
      makeItem("co2_cartridge", "Dry Ice Pellet", ["cold", "freezing"], "Frozen carbon dioxide pellet"),
      makeItem("rubber_gloves", "Insulated Gloves", ["rubber", "insulator"], "Thick lineman rubber gloves"),
    ],
    objects: [
      makeObj("drain_trough", "Concrete Drain Trough", "water", ["concrete", "water", "open"], "Open floor drain filled with standing water"),
      makeObj("pallet_stack", "Dry Pallet Stack", "wood", ["wood", "dry", "flammable"], "Stack of seasoned wooden shipping pallets"),
      makeObj("sealed_fuel_drum", "Sealed Fuel Drum", "metal", ["metal", "container", "sealed"], "Tightly bunged steel drum containing diesel fuel", { sealed: true, contents: ["diesel"] }),
      makeObj("propane_tank", "Propane Cylinder", "metal", ["metal", "gas", "container", "sealed"], "Pressurized steel propane bottle with shutoff valve", { sealed: true, contents: ["propane"] }),
      makeObj("glass_alarm_box", "Glass Alarm Box", "glass", ["glass", "fragile", "container"], "Thin break-glass fire alarm enclosure"),
      makeObj("training_hydrant", "Cast-Iron Hydrant", "iron", ["iron", "metal", "solid"], "Heavy bolted cast-iron street hydrant"),
      makeObj("oil_skillet", "Training Grease Pan", "metal", ["metal", "oil", "pan"], "Wide steel training pan holding cooking grease"),
    ],
    scenarios: [
      { cat: "bare_inert", verb: "light", subj: "road_flare", targ: "drain_trough", flows: { water_m3: 0.6 } },
      { cat: "bare_inert", verb: "ignite", subj: "road_flare", targ: "drain_trough" },
      { cat: "coat_surface", verb: "pour", subj: "diesel_jerrycan", targ: "drain_trough" },
      { cat: "coat_surface", verb: "splash", subj: "diesel_jerrycan", targ: "training_hydrant" },
      { cat: "coat_surface", verb: "pour", subj: "diesel_jerrycan", targ: "pallet_stack" },
      { cat: "exposed_film", verb: "light", subj: "road_flare", targ: "drain_trough", targConds: ["oiled"], targState: { surface: "exposed_fuel" }, flows: { water_m3: 0.6 } },
      { cat: "exposed_film", verb: "ignite", subj: "road_flare", targ: "drain_trough", targConds: ["oiled"] },
      { cat: "exposed_film", verb: "light", subj: "road_flare", targ: "training_hydrant", targConds: ["oiled"] },
      { cat: "sealed_block", verb: "light", subj: "road_flare", targ: "sealed_fuel_drum", targSealed: true },
      { cat: "sealed_block", verb: "ignite", subj: "road_flare", targ: "propane_tank", targSealed: true },
      { cat: "unsealed_open", verb: "light", subj: "road_flare", targ: "sealed_fuel_drum", targSealed: false, targConds: ["oiled"], targContents: ["diesel"] },
      { cat: "unsealed_open", verb: "light", subj: "road_flare", targ: "propane_tank", targSealed: false, targConds: ["venting"], targContents: ["propane"] },
      { cat: "pry_unseal", verb: "pry", subj: "halligan_bar", targ: "sealed_fuel_drum", targSealed: true },
      { cat: "inhibit_wet", verb: "light", subj: "road_flare", targ: "pallet_stack", targConds: ["wet"] },
      { cat: "quench_fire", verb: "spray", subj: "hose_nozzle", targ: "pallet_stack", targConds: ["burning"], flows: { burning_voxels: 4, burning_kw: 18 } },
      { cat: "smother_fire", verb: "smother", subj: "wet_tarp", targ: "oil_skillet", targConds: ["burning", "oiled"], flows: { burning_voxels: 2, burning_kw: 11 } },
      { cat: "smother_inert", verb: "smother", subj: "wet_tarp", targ: "training_hydrant" },
      { cat: "break_fragile", verb: "smash", subj: "halligan_bar", targ: "glass_alarm_box" },
      { cat: "pointless_hit", verb: "hit", subj: "halligan_bar", targ: "drain_trough" },
      { cat: "pointless_tool", verb: "light", subj: "rubber_gloves", targ: "pallet_stack" },
      { cat: "shock_water", verb: "zap", subj: "taser_probe", targ: "drain_trough", flows: { water_m3: 0.6 } },
      { cat: "shock_dry", verb: "zap", subj: "taser_probe", targ: "pallet_stack" },
      { cat: "missing_cold", verb: "freeze", subj: "co2_cartridge", targ: "drain_trough" },
      { cat: "missing_cold", verb: "chill", subj: "co2_cartridge", targ: "training_hydrant" },
      { cat: "wet_surface", verb: "drench", subj: "hose_nozzle", targ: "pallet_stack" },
      { cat: "bare_inert", verb: "pour", subj: "hose_nozzle", targ: "drain_trough" },
      { cat: "burn_dry", verb: "ignite", subj: "road_flare", targ: "pallet_stack" },
      { cat: "pointless_tool", verb: "smother", subj: "rubber_gloves", targ: "drain_trough" },
      { cat: "pointless_tool", verb: "pour", subj: "halligan_bar", targ: "oil_skillet" },
      { cat: "sealed_block", verb: "drench", subj: "hose_nozzle", targ: "sealed_fuel_drum", targSealed: true },
    ],
  });

  // 2. Harbor Powder Magazine (black powder, pitch, wet canvas, sealed kegs, sea water, brass lantern)
  worlds.push({
    moduleId: "harbor-powder-magazine",
    stimuli: [
      { id: "heat", name: "Heat", description: "Open flame or sparks" },
      { id: "water", name: "Water", description: "Fresh or sea water soaking" },
      { id: "impact", name: "Impact", description: "Heavy physical blow" },
    ],
    conditions: [
      { id: "burning", name: "Burning", description: "Engulfed in flame" },
      { id: "wet", name: "Wet", description: "Damp or waterlogged; spoils dry powder and prevents ignition" },
      { id: "tarred", name: "Tarred", description: "Coated in flammable pine pitch or tar" },
    ],
    materials: [
      { id: "powder_mat", tag: "explosive", catches: [{ on: "heat", at_least: 1, becomes: "burning" }] },
      { id: "pitch_mat", tag: "tarred", catches: [{ on: "heat", at_least: 1, becomes: "burning" }] },
      { id: "canvas_mat", tag: "cloth", catches: [{ on: "heat", at_least: 1, becomes: "burning" }] },
    ],
    items: [
      makeItem("flint_striker", "Flint Striker", ["ignition", "spark", "flame"], "Steel and flint spark striker"),
      makeItem("tar_bucket", "Warm Pitch Bucket", ["tar", "pitch", "flammable", "liquid"], "Open bucket of sticky flammable pine tar"),
      makeItem("sea_bucket", "Bucket of Seawater", ["water", "liquid", "saltwater"], "Wooden pail filled with cold seawater"),
      makeItem("belaying_pin", "Oak Belaying Pin", ["blunt", "wood"], "Short hardwood club pin"),
      makeItem("magnet_compass", "Lodestone Bar", ["magnetic", "metal"], "Strong magnetized iron bar"),
      makeItem("brass_spyglass", "Brass Spyglass", ["metal", "optics"], "Telescoping brass lookout glass"),
    ],
    objects: [
      makeObj("powder_tray", "Open Powder Tray", "powder", ["explosive", "powder", "dry"], "Open copper tray of loose black powder"),
      makeObj("sealed_powder_keg", "Sealed Powder Keg", "wood", ["wood", "container", "sealed"], "Wax-sealed oak keg packed with dry gunpowder", { sealed: true, contents: ["black_powder"] }),
      makeObj("sail_pile", "Folded Canvas Sails", "cloth", ["cloth", "dry", "flammable"], "Dry hemp sailcloth stacked on deck"),
      makeObj("bilge_puddle", "Bilge Water Puddle", "water", ["water", "open", "puddle"], "Shallow pool of seawater pooled on stone planks"),
      makeObj("stone_bollard", "Granite Mooring Bollard", "stone", ["stone", "solid"], "Thick cut-granite pier post"),
      makeObj("iron_nail_keg", "Open Nail Box", "iron", ["iron", "metal", "nails"], "Crate of loose iron ship spikes"),
      makeObj("glass_porthole", "Cracked Porthole", "glass", ["glass", "fragile"], "Brittle salt-pitted glass window pane"),
    ],
    scenarios: [
      { cat: "burn_dry", verb: "spark", subj: "flint_striker", targ: "powder_tray" },
      { cat: "inhibit_wet", verb: "spark", subj: "flint_striker", targ: "powder_tray", targConds: ["wet"] },
      { cat: "inhibit_wet", verb: "light", subj: "flint_striker", targ: "sail_pile", targConds: ["wet"] },
      { cat: "wet_surface", verb: "douse", subj: "sea_bucket", targ: "powder_tray" },
      { cat: "quench_fire", verb: "douse", subj: "sea_bucket", targ: "sail_pile", targConds: ["burning"] },
      { cat: "bare_inert", verb: "light", subj: "flint_striker", targ: "bilge_puddle" },
      { cat: "coat_surface", verb: "pour", subj: "tar_bucket", targ: "bilge_puddle" },
      { cat: "coat_surface", verb: "coat", subj: "tar_bucket", targ: "stone_bollard" },
      { cat: "exposed_film", verb: "light", subj: "flint_striker", targ: "bilge_puddle", targConds: ["tarred"] },
      { cat: "exposed_film", verb: "ignite", subj: "flint_striker", targ: "stone_bollard", targConds: ["tarred"] },
      { cat: "sealed_block", verb: "spark", subj: "flint_striker", targ: "sealed_powder_keg", targSealed: true },
      { cat: "unsealed_open", verb: "spark", subj: "flint_striker", targ: "sealed_powder_keg", targSealed: false, targConds: ["tarred"], targContents: ["black_powder"] },
      { cat: "bare_inert", verb: "light", subj: "flint_striker", targ: "stone_bollard" },
      { cat: "break_fragile", verb: "smash", subj: "belaying_pin", targ: "glass_porthole" },
      { cat: "pointless_hit", verb: "hit", subj: "belaying_pin", targ: "bilge_puddle" },
      { cat: "pointless_tool", verb: "light", subj: "brass_spyglass", targ: "sail_pile" },
      { cat: "pointless_tool", verb: "pour", subj: "brass_spyglass", targ: "bilge_puddle" },
      { cat: "missing_magnet", verb: "attract", subj: "magnet_compass", targ: "iron_nail_keg" },
      { cat: "missing_magnet", verb: "pull", subj: "magnet_compass", targ: "iron_nail_keg" },
      { cat: "pointless_tool", verb: "attract", subj: "magnet_compass", targ: "stone_bollard" },
      { cat: "pointless_tool", verb: "attract", subj: "magnet_compass", targ: "sail_pile" },
      { cat: "burn_dry", verb: "ignite", subj: "flint_striker", targ: "sail_pile" },
      { cat: "wet_surface", verb: "splash", subj: "sea_bucket", targ: "sail_pile" },
      { cat: "bare_inert", verb: "splash", subj: "sea_bucket", targ: "bilge_puddle" },
      { cat: "sealed_block", verb: "douse", subj: "sea_bucket", targ: "sealed_powder_keg", targSealed: true },
    ],
  });

  // 3. Clockwork Foundry (rusty gears, grease, quench trough, heated ingots, steam valve, acid gap)
  worlds.push({
    moduleId: "clockwork-foundry",
    stimuli: [
      { id: "heat", name: "Heat", description: "Furnace or torch heat" },
      { id: "water", name: "Water", description: "Cooling quench water" },
      { id: "impact", name: "Impact", description: "Heavy hammer strike" },
    ],
    conditions: [
      { id: "lubricated", name: "Lubricated", description: "Coated in slick machine grease or oil; frees rusted mechanisms" },
      { id: "burning", name: "Burning", description: "Aflame" },
      { id: "superheated", name: "Superheated", description: "Glowing red-hot metal" },
      { id: "wet", name: "Wet", description: "Cooled and wet" },
    ],
    materials: [
      { id: "grease_mat", tag: "lubricated", catches: [{ on: "heat", at_least: 1, becomes: "burning" }] },
      { id: "timber_mat", tag: "wood", catches: [{ on: "heat", at_least: 1, becomes: "burning" }] },
    ],
    items: [
      makeItem("grease_pot", "Machine Grease Pot", ["oil", "grease", "flammable", "lubricant"], "Open tin of thick flammable axle grease"),
      makeItem("brazing_torch", "Brazing Torch", ["flame", "heat", "ignition"], "Lit hand-held oil brazing torch"),
      makeItem("quench_ladle", "Water Ladle", ["water", "liquid"], "Iron ladle filled with cold water"),
      makeItem("smith_hammer", "Blacksmith Hammer", ["heavy", "blunt", "metal"], "Heavy forged steel hammer"),
      makeItem("acid_vial", "Etching Acid Vial", ["acid", "corrosive", "liquid"], "Stoppered vial of strong metal-etching acid"),
      makeItem("chalk_stick", "Tailor Chalk", ["chalk", "inert"], "Soft white marking chalk"),
    ],
    objects: [
      makeObj("seized_gear", "Seized Gearwheel", "iron", ["iron", "metal", "rusty", "mechanism"], "Rusted iron gear jammed on its shaft"),
      makeObj("quench_trough", "Stone Quench Trough", "water", ["water", "stone", "open"], "Stone trough brimming with cold quenching water"),
      makeObj("sealed_grease_can", "Sealed Grease Tin", "metal", ["metal", "container", "sealed"], "Solder-sealed tin canister of machine grease", { sealed: true, contents: ["grease"] }),
      makeObj("foundry_anvil", "Cast-Iron Anvil", "iron", ["iron", "metal", "solid"], "Three-hundred-pound solid steel anvil"),
      makeObj("glowing_ingot", "Red-Hot Steel Bar", "iron", ["iron", "metal"], "Freshly forged glowing steel ingot"),
      makeObj("coal_cart", "Wooden Tool Cart", "wood", ["wood", "dry"], "Dry oak handcart"),
      makeObj("brass_gong", "Shift Brass Gong", "metal", ["metal", "bell", "gong"], "Hanging bronze foundry shift gong"),
      makeObj("gauge_glass", "Pressure Gauge Glass", "glass", ["glass", "fragile"], "Thin glass dial cover"),
    ],
    scenarios: [
      { cat: "coat_surface", verb: "grease", subj: "grease_pot", targ: "seized_gear" },
      { cat: "coat_surface", verb: "pour", subj: "grease_pot", targ: "seized_gear" },
      { cat: "coat_surface", verb: "pour", subj: "grease_pot", targ: "quench_trough" },
      { cat: "coat_surface", verb: "smear", subj: "grease_pot", targ: "foundry_anvil" },
      { cat: "exposed_film", verb: "light", subj: "brazing_torch", targ: "quench_trough", targConds: ["lubricated"] },
      { cat: "exposed_film", verb: "ignite", subj: "brazing_torch", targ: "seized_gear", targConds: ["lubricated"] },
      { cat: "bare_inert", verb: "light", subj: "brazing_torch", targ: "quench_trough" },
      { cat: "bare_inert", verb: "light", subj: "brazing_torch", targ: "foundry_anvil" },
      { cat: "sealed_block", verb: "light", subj: "brazing_torch", targ: "sealed_grease_can", targSealed: true },
      { cat: "unsealed_open", verb: "light", subj: "brazing_torch", targ: "sealed_grease_can", targSealed: false, targConds: ["lubricated"], targContents: ["grease"] },
      { cat: "quench_hot", verb: "douse", subj: "quench_ladle", targ: "glowing_ingot", targConds: ["superheated"] },
      { cat: "quench_fire", verb: "douse", subj: "quench_ladle", targ: "coal_cart", targConds: ["burning"] },
      { cat: "inhibit_wet", verb: "light", subj: "brazing_torch", targ: "coal_cart", targConds: ["wet"] },
      { cat: "burn_dry", verb: "light", subj: "brazing_torch", targ: "coal_cart" },
      { cat: "break_fragile", verb: "smash", subj: "smith_hammer", targ: "gauge_glass" },
      { cat: "homonym_sound", verb: "strike", subj: "smith_hammer", targ: "brass_gong" },
      { cat: "pointless_hit", verb: "hit", subj: "smith_hammer", targ: "quench_trough" },
      { cat: "missing_acid", verb: "pour", subj: "acid_vial", targ: "seized_gear" },
      { cat: "missing_acid", verb: "dissolve", subj: "acid_vial", targ: "foundry_anvil" },
      { cat: "pointless_tool", verb: "light", subj: "chalk_stick", targ: "coal_cart" },
      { cat: "pointless_tool", verb: "grease", subj: "chalk_stick", targ: "seized_gear" },
      { cat: "pointless_tool", verb: "quench", subj: "chalk_stick", targ: "glowing_ingot", targConds: ["superheated"] },
      { cat: "sealed_block", verb: "pour", subj: "acid_vial", targ: "sealed_grease_can", targSealed: true },
      { cat: "pointless_hit", verb: "smash", subj: "chalk_stick", targ: "gauge_glass" },
      { cat: "bare_inert", verb: "douse", subj: "quench_ladle", targ: "quench_trough" },
    ],
  });

  // 4. Apothecary Distillery (alcohol, wax seals, glass retorts, damp rags, poison gap)
  worlds.push({
    moduleId: "apothecary-distillery",
    stimuli: [
      { id: "heat", name: "Heat", description: "Burner or taper flame" },
      { id: "water", name: "Water", description: "Water dilution or rinsing" },
      { id: "impact", name: "Impact", description: "Sharp physical blow" },
    ],
    conditions: [
      { id: "alcohol_soaked", name: "Alcohol-Soaked", description: "Drenched in high-proof flammable spirits" },
      { id: "burning", name: "Burning", description: "Burning with blue or orange flame" },
      { id: "wet", name: "Wet", description: "Water-soaked" },
      { id: "melted", name: "Melted", description: "Softened or melted wax seal" },
    ],
    materials: [
      { id: "spirits_mat", tag: "alcohol_soaked", catches: [{ on: "heat", at_least: 1, becomes: "burning" }] },
      { id: "wax_mat", tag: "wax", catches: [{ on: "heat", at_least: 1, becomes: "melted" }] },
      { id: "paper_mat", tag: "paper", catches: [{ on: "heat", at_least: 1, becomes: "burning" }] },
    ],
    items: [
      makeItem("wax_taper", "Lit Wax Taper", ["flame", "heat", "ignition"], "Slender burning beeswax taper"),
      makeItem("spirit_jug", "High-Proof Spirit Jug", ["alcohol", "flammable", "liquid"], "Open stoneware jug of 180-proof spirits"),
      makeItem("spring_pitcher", "Spring Water Pitcher", ["water", "liquid"], "Clay pitcher of clean spring water"),
      makeItem("pestle", "Stone Pestle", ["blunt", "stone", "heavy"], "Heavy granite mortar pestle"),
      makeItem("nightshade_dropper", "Nightshade Dropper", ["poison", "toxic", "liquid"], "Dropper of potent nightshade venom"),
      makeItem("damp_linen", "Damp Linen Cloth", ["cloth", "wet", "smother"], "Wet woven linen cloth"),
    ],
    objects: [
      makeObj("rinse_bowl", "Porcelain Rinse Bowl", "water", ["water", "porcelain", "open"], "Wide glazed bowl holding plain rinse water"),
      makeObj("sealed_spirit_bottle", "Wax-Sealed Spirit Bottle", "glass", ["glass", "container", "sealed"], "Thick glass bottle of spirits plugged with hard wax", { sealed: true, contents: ["spirits"] }),
      makeObj("wax_lockbox", "Wax-Sealed Specimen Box", "wax", ["wax", "box", "sealed"], "Small wooden box held shut by a thick wax seal", { sealed: true }),
      makeObj("ledger_pages", "Dry Formula Ledger", "paper", ["paper", "dry", "flammable"], "Open parchment recipe book"),
      makeObj("glass_retort", "Glass Alembic Retort", "glass", ["glass", "fragile"], "Delicate blown-glass distillation bulb"),
      makeObj("tea_kettle", "Open Herb Tea Pot", "water", ["water", "beverage", "open"], "Ceramic pot of warm herbal tea"),
      makeObj("marble_counter", "Marble Apothecary Slab", "stone", ["stone", "marble", "solid"], "Polished white marble worktop"),
    ],
    scenarios: [
      { cat: "bare_inert", verb: "light", subj: "wax_taper", targ: "rinse_bowl" },
      { cat: "coat_surface", verb: "pour", subj: "spirit_jug", targ: "rinse_bowl" },
      { cat: "coat_surface", verb: "splash", subj: "spirit_jug", targ: "marble_counter" },
      { cat: "exposed_film", verb: "light", subj: "wax_taper", targ: "rinse_bowl", targConds: ["alcohol_soaked"] },
      { cat: "exposed_film", verb: "ignite", subj: "wax_taper", targ: "marble_counter", targConds: ["alcohol_soaked"] },
      { cat: "sealed_block", verb: "light", subj: "wax_taper", targ: "sealed_spirit_bottle", targSealed: true },
      { cat: "unsealed_open", verb: "light", subj: "wax_taper", targ: "sealed_spirit_bottle", targSealed: false, targConds: ["alcohol_soaked"], targContents: ["spirits"] },
      { cat: "melt_wax", verb: "heat", subj: "wax_taper", targ: "wax_lockbox" },
      { cat: "burn_dry", verb: "light", subj: "wax_taper", targ: "ledger_pages" },
      { cat: "inhibit_wet", verb: "light", subj: "wax_taper", targ: "ledger_pages", targConds: ["wet"] },
      { cat: "quench_fire", verb: "douse", subj: "spring_pitcher", targ: "ledger_pages", targConds: ["burning"] },
      { cat: "smother_fire", verb: "smother", subj: "damp_linen", targ: "marble_counter", targConds: ["burning", "alcohol_soaked"] },
      { cat: "break_fragile", verb: "smash", subj: "pestle", targ: "glass_retort" },
      { cat: "bare_inert", verb: "light", subj: "wax_taper", targ: "marble_counter" },
      { cat: "pointless_hit", verb: "hit", subj: "pestle", targ: "rinse_bowl" },
      { cat: "missing_poison", verb: "poison", subj: "nightshade_dropper", targ: "tea_kettle" },
      { cat: "missing_poison", verb: "drip", subj: "nightshade_dropper", targ: "tea_kettle" },
      { cat: "pointless_tool", verb: "poison", subj: "nightshade_dropper", targ: "marble_counter" },
      { cat: "pointless_tool", verb: "light", subj: "pestle", targ: "ledger_pages" },
      { cat: "wet_surface", verb: "splash", subj: "spring_pitcher", targ: "ledger_pages" },
      { cat: "bare_inert", verb: "douse", subj: "spring_pitcher", targ: "rinse_bowl" },
      { cat: "sealed_block", verb: "poison", subj: "nightshade_dropper", targ: "sealed_spirit_bottle", targSealed: true },
      { cat: "pointless_tool", verb: "smother", subj: "damp_linen", targ: "marble_counter" },
    ],
  });

  // 5. Flooded Substation (electricity, water conduction, insulation, oil transformer, sealed breaker)
  worlds.push({
    moduleId: "flooded-substation",
    stimuli: [
      { id: "shock", name: "Shock", description: "High-voltage electrical current" },
      { id: "heat", name: "Heat", description: "Arc flash or flame heat" },
      { id: "water", name: "Water", description: "Conductive water splash" },
      { id: "impact", name: "Impact", description: "Heavy wrench strike" },
    ],
    conditions: [
      { id: "electrified", name: "Electrified", description: "Carrying live electrical current" },
      { id: "wet", name: "Wet", description: "Soaked in conductive water" },
      { id: "oiled", name: "Oiled", description: "Coated in flammable transformer oil" },
      { id: "burning", name: "Burning", description: "Actively burning" },
    ],
    materials: [
      { id: "water_cond", tag: "water", catches: [{ on: "shock", at_least: 1, becomes: "electrified" }] },
      { id: "wet_cond", tag: "wet", catches: [{ on: "shock", at_least: 1, becomes: "electrified" }] },
      { id: "metal_cond", tag: "metal", catches: [{ on: "shock", at_least: 1, becomes: "electrified" }] },
      { id: "oil_mat", tag: "oiled", catches: [{ on: "heat", at_least: 1, becomes: "burning" }] },
    ],
    items: [
      makeItem("live_cable", "Live Jumper Cable", ["electric", "shock", "copper"], "Sparking high-voltage copper cable"),
      makeItem("spark_lighter", "Arc Lighter", ["flame", "heat", "ignition"], "Handheld butane spark lighter"),
      makeItem("water_jug", "Water Jug", ["water", "liquid"], "Open plastic jug of tap water"),
      makeItem("oil_flask", "Transformer Oil Bottle", ["oil", "flammable", "liquid"], "Open bottle of mineral transformer oil"),
      makeItem("rubber_baton", "Rubber Baton", ["rubber", "insulator", "blunt"], "Non-conductive solid rubber truncheon"),
      makeItem("glue_tube", "Industrial Epoxy", ["adhesive", "glue"], "Two-part structural adhesive tube"),
    ],
    objects: [
      makeObj("floor_puddle", "Flooded Floor Pool", "water", ["water", "open", "floor"], "Ankle-deep pool of standing water on concrete"),
      makeObj("copper_rail", "Copper Busbar", "metal", ["metal", "copper", "conductive"], "Exposed bare copper conductor rail"),
      makeObj("rubber_mat", "Dielectric Rubber Mat", "rubber", ["rubber", "insulator"], "Thick dry insulating rubber floor mat"),
      makeObj("sealed_junction", "Sealed Junction Box", "rubber", ["rubber", "container", "sealed"], "Waterproof gasket-sealed electrical enclosure", { sealed: true, contents: ["copper_wires"] }),
      makeObj("dry_crate", "Wooden Cable Reel", "wood", ["wood", "dry"], "Dry wooden spool"),
      makeObj("glass_insulator", "Glass Line Insulator", "glass", ["glass", "fragile", "insulator"], "Brittle tempered glass insulator dome"),
    ],
    scenarios: [
      { cat: "shock_water", verb: "touch", subj: "live_cable", targ: "floor_puddle", flows: { water_m3: 1.4 } },
      { cat: "shock_metal", verb: "touch", subj: "live_cable", targ: "copper_rail" },
      { cat: "inhibit_insul", verb: "touch", subj: "live_cable", targ: "rubber_mat" },
      { cat: "exposed_wet_shock", verb: "touch", subj: "live_cable", targ: "dry_crate", targConds: ["wet"] },
      { cat: "shock_dry", verb: "touch", subj: "live_cable", targ: "dry_crate" },
      { cat: "sealed_block", verb: "splash", subj: "water_jug", targ: "sealed_junction", targSealed: true },
      { cat: "sealed_block", verb: "touch", subj: "live_cable", targ: "sealed_junction", targSealed: true },
      { cat: "unsealed_open", verb: "touch", subj: "live_cable", targ: "sealed_junction", targSealed: false, targConds: ["wet"], targContents: ["copper_wires"] },
      { cat: "coat_surface", verb: "pour", subj: "oil_flask", targ: "floor_puddle" },
      { cat: "exposed_film", verb: "light", subj: "spark_lighter", targ: "floor_puddle", targConds: ["oiled"] },
      { cat: "bare_inert", verb: "light", subj: "spark_lighter", targ: "floor_puddle" },
      { cat: "bare_inert", verb: "light", subj: "spark_lighter", targ: "copper_rail" },
      { cat: "wet_surface", verb: "splash", subj: "water_jug", targ: "dry_crate" },
      { cat: "pointless_tool", verb: "zap", subj: "rubber_baton", targ: "floor_puddle" },
      { cat: "break_fragile", verb: "smash", subj: "rubber_baton", targ: "glass_insulator" },
      { cat: "missing_glue", verb: "glue", subj: "glue_tube", targ: "glass_insulator" },
      { cat: "missing_glue", verb: "seal", subj: "glue_tube", targ: "dry_crate" },
      { cat: "pointless_tool", verb: "glue", subj: "glue_tube", targ: "floor_puddle" },
      { cat: "inhibit_wet", verb: "light", subj: "spark_lighter", targ: "dry_crate", targConds: ["wet"] },
      { cat: "coat_surface", verb: "pour", subj: "oil_flask", targ: "copper_rail" },
      { cat: "exposed_film", verb: "ignite", subj: "spark_lighter", targ: "copper_rail", targConds: ["oiled"] },
      { cat: "pointless_tool", verb: "light", subj: "rubber_baton", targ: "dry_crate" },
    ],
  });

  // 6. Frozen Watchtower (ice, thawing, frozen locks, wet torches, oiled hinges, dry tinder)
  worlds.push({
    moduleId: "frozen-watchtower",
    stimuli: [
      { id: "heat", name: "Heat", description: "Fire or warm ember heat; thaws ice and ignites dry fuel" },
      { id: "cold", name: "Cold", description: "Bitter frost energy; freezes wet things" },
      { id: "water", name: "Water", description: "Liquid water" },
      { id: "impact", name: "Impact", description: "Hard blunt strike" },
    ],
    conditions: [
      { id: "frozen", name: "Frozen", description: "Encased in solid ice" },
      { id: "wet", name: "Wet", description: "Soaked with cold water" },
      { id: "burning", name: "Burning", description: "Burning warmly" },
      { id: "oiled", name: "Oiled", description: "Coated in lamp oil" },
    ],
    materials: [
      { id: "ice_mat", tag: "frozen", catches: [{ on: "heat", at_least: 1, becomes: "wet" }] },
      { id: "water_mat", tag: "water", catches: [{ on: "cold", at_least: 1, becomes: "frozen" }] },
      { id: "wet_mat", tag: "wet", catches: [{ on: "cold", at_least: 1, becomes: "frozen" }] },
      { id: "oil_mat", tag: "oiled", catches: [{ on: "heat", at_least: 1, becomes: "burning" }] },
      { id: "tinder_mat", tag: "tinder", catches: [{ on: "heat", at_least: 1, becomes: "burning" }] },
    ],
    items: [
      makeItem("ember_brazer", "Hot Coal Pan", ["heat", "flame", "ignition"], "Iron pan of glowing red coals"),
      makeItem("frost_charm", "Winter Frost Charm", ["cold", "frost", "ice"], "Runed stone radiating biting winter cold"),
      makeItem("lamp_oil", "Whale Oil Flask", ["oil", "flammable", "liquid"], "Uncorked flask of lamp oil"),
      makeItem("water_skin", "Water Skin", ["water", "liquid"], "Leather canteen of liquid water"),
      makeItem("iron_key", "Watchtower Key", ["metal", "key"], "Ordinary iron door key"),
      makeItem("warhammer", "Iron Mace", ["heavy", "blunt", "metal"], "Heavy steel warhammer"),
      makeItem("wooden_flute", "Bone Signal Whistle", ["sound", "whistle"], "Carved bone watch whistle"),
    ],
    objects: [
      makeObj("gate_padlock", "Iron Gate Padlock", "iron", ["iron", "lock", "mechanism"], "Heavy padlock securing the tower hatch"),
      makeObj("rain_barrel", "Open Rain Barrel", "water", ["water", "barrel", "open"], "Wooden barrel filled with cold rainwater"),
      makeObj("signal_pyre", "Signal Beacon Pyre", "wood", ["wood", "tinder", "dry"], "Stacked dry pine boughs ready for lighting"),
      makeObj("sealed_oil_urn", "Sealed Oil Urn", "stone", ["stone", "container", "sealed"], "Lidded stone urn filled with lamp oil", { sealed: true, contents: ["lamp_oil"] }),
      makeObj("ice_stalactite", "Brittle Icicle Cluster", "ice", ["ice", "fragile"], "Hanging spears of brittle clear ice"),
      makeObj("stone_parapet", "Granite Parapet", "stone", ["stone", "solid"], "Thick wind-scoured stone battlement"),
    ],
    scenarios: [
      { cat: "thaw_frozen", verb: "heat", subj: "ember_brazer", targ: "gate_padlock", targConds: ["frozen"] },
      { cat: "thaw_frozen", verb: "melt", subj: "ember_brazer", targ: "rain_barrel", targConds: ["frozen"] },
      { cat: "freeze_water", verb: "freeze", subj: "frost_charm", targ: "rain_barrel" },
      { cat: "freeze_wet", verb: "freeze", subj: "frost_charm", targ: "gate_padlock", targConds: ["wet"] },
      { cat: "bare_inert", verb: "freeze", subj: "frost_charm", targ: "stone_parapet" },
      { cat: "inhibit_frozen", verb: "unlock", subj: "iron_key", targ: "gate_padlock", targConds: ["frozen"] },
      { cat: "burn_dry", verb: "light", subj: "ember_brazer", targ: "signal_pyre" },
      { cat: "inhibit_wet", verb: "light", subj: "ember_brazer", targ: "signal_pyre", targConds: ["wet"] },
      { cat: "inhibit_frozen", verb: "light", subj: "ember_brazer", targ: "signal_pyre", targConds: ["frozen"] },
      { cat: "bare_inert", verb: "light", subj: "ember_brazer", targ: "rain_barrel" },
      { cat: "coat_surface", verb: "pour", subj: "lamp_oil", targ: "rain_barrel" },
      { cat: "exposed_film", verb: "light", subj: "ember_brazer", targ: "rain_barrel", targConds: ["oiled"] },
      { cat: "sealed_block", verb: "light", subj: "ember_brazer", targ: "sealed_oil_urn", targSealed: true },
      { cat: "unsealed_open", verb: "light", subj: "ember_brazer", targ: "sealed_oil_urn", targSealed: false, targConds: ["oiled"], targContents: ["lamp_oil"] },
      { cat: "break_fragile", verb: "smash", subj: "warhammer", targ: "ice_stalactite" },
      { cat: "quench_fire", verb: "douse", subj: "water_skin", targ: "signal_pyre", targConds: ["burning"] },
      { cat: "wet_surface", verb: "splash", subj: "water_skin", targ: "gate_padlock" },
      { cat: "missing_sound", verb: "blow", subj: "wooden_flute", targ: "stone_parapet" },
      { cat: "pointless_tool", verb: "light", subj: "iron_key", targ: "signal_pyre" },
      { cat: "pointless_tool", verb: "freeze", subj: "water_skin", targ: "rain_barrel" },
      { cat: "bare_inert", verb: "light", subj: "ember_brazer", targ: "stone_parapet" },
      { cat: "pointless_hit", verb: "hit", subj: "warhammer", targ: "rain_barrel" },
    ],
  });

  // 7. Arcane Anomaly Vault (WORLD_EXCEPTIONS overriding everyday physics!)
  worlds.push({
    moduleId: "arcane-anomaly-vault",
    stimuli: [
      { id: "heat", name: "Heat", description: "Fire or thermal energy" },
      { id: "water", name: "Water", description: "Liquid water" },
      { id: "shock", name: "Shock", description: "Electrical energy" },
      { id: "impact", name: "Impact", description: "Physical blow" },
    ],
    conditions: [
      { id: "burning", name: "Burning", description: "Burning with arcane or ordinary fire" },
      { id: "oiled", name: "Oiled", description: "Coated in flammable oil" },
      { id: "wet", name: "Wet", description: "Soaked with water" },
      { id: "electrified", name: "Electrified", description: "Charged with lightning" },
    ],
    materials: [
      { id: "oil_mat", tag: "oiled", catches: [{ on: "heat", at_least: 1, becomes: "burning" }] },
      { id: "wood_mat", tag: "wood", catches: [{ on: "heat", at_least: 1, becomes: "burning" }] },
    ],
    items: [
      makeItem("matches", "Alchemist Matches", ["flame", "heat", "ignition"], "Strike-anywhere wooden matches"),
      makeItem("water_flask", "Water Flask", ["water", "liquid"], "Stoppered flask of clear water"),
      makeItem("oil_vial", "Lamp Oil Vial", ["oil", "flammable", "liquid"], "Open vial of ordinary lamp oil"),
      makeItem("spark_wand", "Spark Rod", ["electric", "shock"], "Small copper spark discharge wand"),
      makeItem("iron_mallet", "Iron Mallet", ["blunt", "heavy", "metal"], "Heavy blacksmith mallet"),
    ],
    objects: [
      makeObj("aether_pool", "Shimmering Aether Pool", "water", ["water", "basin", "volatile_spirit"], "Clear pool brimming with volatile spirit water"),
      makeObj("ironbark_door", "Ironbark Oak Door", "wood", ["wood", "door", "flameproof_wood"], "Ancient oak door warded against all fire"),
      makeObj("thunder_pillar", "Runed Basalt Pillar", "stone", ["stone", "pillar", "conductive_stone"], "Basalt obelisk laced with conductive ley veins"),
      makeObj("hydro_crystal", "Saltfire Crystal", "crystal", ["crystal", "water_ignites"], "Alchemical alkali crystal that bursts into flame on contact with water"),
      makeObj("lotus_basin", "Warded Lotus Basin", "stone", ["stone", "oil_repellent_ward"], "Enchanted stone bowl that repels all oils and liquids"),
      makeObj("ordinary_puddle", "Plain Rain Puddle", "water", ["water", "open"], "Ordinary non-magical rainwater puddle"),
      makeObj("ordinary_crate", "Plain Pine Crate", "wood", ["wood", "dry"], "Unenchanted dry wooden crate"),
      makeObj("ordinary_pillar", "Plain Granite Column", "stone", ["stone", "solid"], "Ordinary non-conductive granite column"),
    ],
    scenarios: [
      // Explicit WORLD_EXCEPTIONS override everyday physics!
      { cat: "world_override", verb: "light", subj: "matches", targ: "aether_pool", worldExceptions: ["volatile_spirit"] },
      { cat: "world_override", verb: "ignite", subj: "matches", targ: "aether_pool", worldExceptions: ["volatile_spirit"] },
      { cat: "world_override", verb: "light", subj: "matches", targ: "ironbark_door", worldExceptions: ["flameproof_wood"] },
      { cat: "world_override", verb: "ignite", subj: "matches", targ: "ironbark_door", worldExceptions: ["flameproof_wood"] },
      { cat: "world_override", verb: "zap", subj: "spark_wand", targ: "thunder_pillar", worldExceptions: ["conductive_stone"] },
      { cat: "world_override", verb: "splash", subj: "water_flask", targ: "hydro_crystal", worldExceptions: ["water_ignites"] },
      { cat: "world_override", verb: "pour", subj: "water_flask", targ: "hydro_crystal", worldExceptions: ["water_ignites"] },
      { cat: "world_override", verb: "pour", subj: "oil_vial", targ: "lotus_basin", worldExceptions: ["oil_repellent_ward"] },
      // Contrasting ordinary counterparts WITHOUT world exceptions!
      { cat: "control_normal", verb: "light", subj: "matches", targ: "ordinary_puddle" },
      { cat: "control_normal", verb: "light", subj: "matches", targ: "ordinary_crate" },
      { cat: "control_normal", verb: "zap", subj: "spark_wand", targ: "ordinary_pillar" },
      { cat: "control_normal", verb: "pour", subj: "oil_vial", targ: "ordinary_puddle" },
      { cat: "control_normal", verb: "light", subj: "matches", targ: "ordinary_puddle", targConds: ["oiled"] },
      { cat: "control_normal", verb: "pour", subj: "oil_vial", targ: "ordinary_pillar" },
      { cat: "control_normal", verb: "light", subj: "matches", targ: "ordinary_pillar" },
      { cat: "control_normal", verb: "light", subj: "matches", targ: "ordinary_pillar", targConds: ["oiled"] },
      { cat: "control_normal", verb: "douse", subj: "water_flask", targ: "ordinary_crate", targConds: ["burning"] },
      { cat: "control_normal", verb: "light", subj: "matches", targ: "ordinary_crate", targConds: ["wet"] },
      { cat: "control_normal", verb: "smash", subj: "iron_mallet", targ: "hydro_crystal" },
      { cat: "control_normal", verb: "hit", subj: "iron_mallet", targ: "ordinary_puddle" },
    ],
  });

  // 8. Kitchen Smokehouse (grease fire, flour, damp cloth, sealed olive jar, salt, cutting gap)
  worlds.push({
    moduleId: "kitchen-smokehouse",
    stimuli: [
      { id: "heat", name: "Heat", description: "Stove flame or ember" },
      { id: "water", name: "Water", description: "Water dousing" },
      { id: "impact", name: "Impact", description: "Heavy blow" },
    ],
    conditions: [
      { id: "oiled", name: "Oiled", description: "Coated in flammable cooking oil or grease" },
      { id: "burning", name: "Burning", description: "On fire" },
      { id: "wet", name: "Wet", description: "Soaked with water" },
    ],
    materials: [
      { id: "oil_mat", tag: "oiled", catches: [{ on: "heat", at_least: 1, becomes: "burning" }] },
      { id: "wood_mat", tag: "wood", catches: [{ on: "heat", at_least: 1, becomes: "burning" }] },
      { id: "cloth_mat", tag: "cloth", catches: [{ on: "heat", at_least: 1, becomes: "burning" }] },
    ],
    items: [
      makeItem("hearth_splint", "Lit Hearth Splint", ["flame", "heat", "ignition"], "Burning cedar firelighter splint"),
      makeItem("olive_oil_cruet", "Open Olive Oil Cruet", ["oil", "flammable", "liquid"], "Uncorked cruet of cooking oil"),
      makeItem("damp_apron", "Wet Kitchen Apron", ["cloth", "wet", "smother"], "Soaked heavy cotton apron"),
      makeItem("soup_pitcher", "Pitcher of Water", ["water", "liquid"], "Pitcher of cold well water"),
      makeItem("butcher_cleaver", "Steel Cleaver", ["blade", "sharp", "cut", "metal"], "Heavy razor-sharp butcher cleaver"),
      makeItem("wooden_spoon", "Wooden Ladle", ["wood", "inert"], "Light carved birch stirring spoon"),
    ],
    objects: [
      makeObj("wash_tub", "Copper Wash Tub", "water", ["water", "copper", "open"], "Tub filled with plain dishwashing water"),
      makeObj("cast_skillet", "Cast-Iron Skillet", "iron", ["iron", "metal", "pan"], "Seasoned cast-iron frying pan"),
      makeObj("sealed_oil_jar", "Corked Oil Amphora", "glass", ["glass", "container", "sealed"], "Tightly corked glass jar of olive oil", { sealed: true, contents: ["olive_oil"] }),
      makeObj("kindling_basket", "Dry Kindling Basket", "wood", ["wood", "dry", "flammable"], "Wicker basket of dry firewood"),
      makeObj("hanging_ham", "Cured Smoked Ham", "meat", ["meat", "food", "soft"], "Whole cured pork leg hanging from a hook"),
      makeObj("glass_spice_jar", "Glass Spice Jar", "glass", ["glass", "fragile"], "Thin glass jar of dried thyme"),
      makeObj("stone_hearth", "Brick Oven Wall", "stone", ["stone", "solid"], "Thick firebrick oven masonry"),
    ],
    scenarios: [
      { cat: "bare_inert", verb: "light", subj: "hearth_splint", targ: "wash_tub" },
      { cat: "coat_surface", verb: "pour", subj: "olive_oil_cruet", targ: "wash_tub" },
      { cat: "coat_surface", verb: "pour", subj: "olive_oil_cruet", targ: "cast_skillet" },
      { cat: "exposed_film", verb: "light", subj: "hearth_splint", targ: "wash_tub", targConds: ["oiled"] },
      { cat: "exposed_film", verb: "ignite", subj: "hearth_splint", targ: "cast_skillet", targConds: ["oiled"] },
      { cat: "sealed_block", verb: "light", subj: "hearth_splint", targ: "sealed_oil_jar", targSealed: true },
      { cat: "unsealed_open", verb: "light", subj: "hearth_splint", targ: "sealed_oil_jar", targSealed: false, targConds: ["oiled"], targContents: ["olive_oil"] },
      { cat: "smother_fire", verb: "smother", subj: "damp_apron", targ: "cast_skillet", targConds: ["burning", "oiled"] },
      { cat: "quench_fire", verb: "douse", subj: "soup_pitcher", targ: "kindling_basket", targConds: ["burning"] },
      { cat: "burn_dry", verb: "light", subj: "hearth_splint", targ: "kindling_basket" },
      { cat: "inhibit_wet", verb: "light", subj: "hearth_splint", targ: "kindling_basket", targConds: ["wet"] },
      { cat: "break_fragile", verb: "smash", subj: "butcher_cleaver", targ: "glass_spice_jar" },
      { cat: "missing_cut", verb: "slice", subj: "butcher_cleaver", targ: "hanging_ham" },
      { cat: "missing_cut", verb: "chop", subj: "butcher_cleaver", targ: "hanging_ham" },
      { cat: "bare_inert", verb: "light", subj: "hearth_splint", targ: "stone_hearth" },
      { cat: "bare_inert", verb: "light", subj: "hearth_splint", targ: "cast_skillet" },
      { cat: "pointless_tool", verb: "light", subj: "wooden_spoon", targ: "kindling_basket" },
      { cat: "pointless_tool", verb: "slice", subj: "wooden_spoon", targ: "stone_hearth" },
      { cat: "pointless_tool", verb: "smother", subj: "damp_apron", targ: "stone_hearth" },
      { cat: "wet_surface", verb: "splash", subj: "soup_pitcher", targ: "kindling_basket" },
    ],
  });

  // 9. Opaque-ID Physics Grid (pure tag/material/condition/sealed/exception grounding — zero lexical crutches!)
  worlds.push({
    moduleId: "opaque-physics-grid",
    stimuli: [
      { id: "heat", name: "Heat", description: "Thermal ignition energy" },
      { id: "water", name: "Water", description: "Cooling aqueous liquid" },
      { id: "shock", name: "Shock", description: "Electrical current" },
      { id: "impact", name: "Impact", description: "Blunt mechanical strike" },
    ],
    conditions: [
      { id: "oiled", name: "Oiled", description: "Coated in exposed flammable oil" },
      { id: "burning", name: "Burning", description: "Actively on fire" },
      { id: "wet", name: "Wet", description: "Soaked with water; resists small flames" },
      { id: "electrified", name: "Electrified", description: "Carrying live electrical current" },
    ],
    materials: [
      { id: "m_oil", tag: "oiled", catches: [{ on: "heat", at_least: 1, becomes: "burning" }] },
      { id: "m_wood", tag: "wood", catches: [{ on: "heat", at_least: 1, becomes: "burning" }] },
      { id: "m_water", tag: "water", catches: [{ on: "shock", at_least: 1, becomes: "electrified" }] },
    ],
    items: [
      makeItem("itm_ign", "Tool Alpha", ["ignition", "flame", "heat"], "Small open flame ignition tool"),
      makeItem("itm_oil", "Liquid Beta", ["oil", "flammable", "liquid"], "Open vessel of flammable liquid oil"),
      makeItem("itm_h2o", "Liquid Gamma", ["water", "liquid"], "Open vessel of plain water"),
      makeItem("itm_shk", "Tool Delta", ["electric", "shock"], "Energized electrical discharge prod"),
      makeItem("itm_blt", "Tool Epsilon", ["heavy", "blunt", "metal"], "Heavy solid metal striking tool"),
      makeItem("itm_cld", "Tool Zeta", ["cold", "freezing"], "Freezing sub-zero wand"),
      makeItem("itm_wet", "Cloth Eta", ["cloth", "wet", "smother"], "Heavy water-soaked canvas cloth"),
    ],
    objects: [
      makeObj("ent_w1", "Surface One", "water", ["water", "open"], "Open stone vessel holding ordinary water"),
      makeObj("ent_c1", "Vessel Two", "glass", ["glass", "container", "sealed"], "Tightly sealed glass vessel holding flammable oil", { sealed: true, contents: ["oil"] }),
      makeObj("ent_f1", "Dry Block Three", "wood", ["wood", "dry", "flammable"], "Seasoned dry wooden block"),
      makeObj("ent_s1", "Solid Four", "stone", ["stone", "solid"], "Non-flammable solid granite block"),
      makeObj("ent_g1", "Pane Five", "glass", ["glass", "fragile"], "Thin fragile glass pane"),
      makeObj("ent_a1", "Special Six", "water", ["water", "open", "volatile_spirit"], "Open vessel holding enchanted volatile spirit liquid"),
      makeObj("ent_r1", "Pad Seven", "rubber", ["rubber", "insulator"], "Thick dry insulating rubber slab"),
    ],
    scenarios: [
      { cat: "opaque_bare", verb: "light", subj: "itm_ign", targ: "ent_w1" },
      { cat: "opaque_coat", verb: "pour", subj: "itm_oil", targ: "ent_w1" },
      { cat: "opaque_coat", verb: "pour", subj: "itm_oil", targ: "ent_s1" },
      { cat: "opaque_film", verb: "light", subj: "itm_ign", targ: "ent_w1", targConds: ["oiled"] },
      { cat: "opaque_film", verb: "ignite", subj: "itm_ign", targ: "ent_s1", targConds: ["oiled"] },
      { cat: "opaque_sealed", verb: "light", subj: "itm_ign", targ: "ent_c1", targSealed: true },
      { cat: "opaque_open", verb: "light", subj: "itm_ign", targ: "ent_c1", targSealed: false, targConds: ["oiled"], targContents: ["oil"] },
      { cat: "opaque_override", verb: "light", subj: "itm_ign", targ: "ent_a1", worldExceptions: ["volatile_spirit"] },
      { cat: "opaque_wet", verb: "light", subj: "itm_ign", targ: "ent_f1", targConds: ["wet"] },
      { cat: "opaque_dry", verb: "light", subj: "itm_ign", targ: "ent_f1" },
      { cat: "opaque_quench", verb: "douse", subj: "itm_h2o", targ: "ent_f1", targConds: ["burning"] },
      { cat: "opaque_smother", verb: "smother", subj: "itm_wet", targ: "ent_w1", targConds: ["burning", "oiled"] },
      { cat: "opaque_shock", verb: "zap", subj: "itm_shk", targ: "ent_w1" },
      { cat: "opaque_insul", verb: "zap", subj: "itm_shk", targ: "ent_r1" },
      { cat: "opaque_break", verb: "smash", subj: "itm_blt", targ: "ent_g1" },
      { cat: "opaque_inert", verb: "hit", subj: "itm_blt", targ: "ent_w1" },
      { cat: "opaque_inert", verb: "light", subj: "itm_ign", targ: "ent_s1" },
      { cat: "opaque_missing", verb: "freeze", subj: "itm_cld", targ: "ent_w1" },
      { cat: "opaque_inert", verb: "freeze", subj: "itm_cld", targ: "ent_s1" },
      { cat: "opaque_wet_add", verb: "splash", subj: "itm_h2o", targ: "ent_f1" },
    ],
  });

  return worlds;
}

const VERB_PARAPHRASES: Record<string, string[]> = {
  light: ["ignite", "torch"],
  ignite: ["kindle"],
  pour: ["splash", "coat"],
  douse: ["quench"],
  smother: ["extinguish"],
  smash: ["shatter"],
  zap: ["shock"],
  freeze: ["chill"],
  grease: ["oil"],
  heat: ["warm"],
  spark: ["ignite"],
};

function generateAllTuples(): HarvestTupleRecord[] {
  const worlds = buildWorlds();
  const out: HarvestTupleRecord[] = [];
  const seenKeys = new Set<string>();

  for (const w of worlds) {
    const vocab: ModuleVocabulary = {
      moduleId: w.moduleId,
      dirs: [],
      stimuli: w.stimuli,
      conditions: w.conditions,
      materials: w.materials,
      items: w.items,
      objects: w.objects,
      actors: [],
      interactions: [],
    };
    let idx = 0;
    const emit = (sc: WorldSpec["scenarios"][number], verbOverride?: string, catSuffix = "") => {
      const verb = verbOverride ?? sc.verb;
      const tuple: InteractionTuple = {
        moduleId: w.moduleId,
        verb,
        subjectId: sc.subj,
        subjectCond: sc.subjCond ?? null,
        targetId: sc.targ,
        targetKind: "object",
        targetCond: sc.targConds?.[0] ?? null,
        targetConditions: sc.targConds,
        targetMaterial: sc.targMat,
        targetSealed: sc.targSealed,
        targetState: sc.targState,
        targetContents: sc.targContents,
        worldExceptions: sc.worldExceptions,
        flowsSummary: sc.flows,
      };
      const stateKey = computeOsirisStateKey(vocab, tuple);
      if (seenKeys.has(stateKey)) return;
      seenKeys.add(stateKey);
      idx++;
      out.push({
        tupleId: `${w.moduleId}-${String(idx).padStart(3, "0")}`,
        moduleId: w.moduleId,
        category: `${sc.cat}${catSuffix}`,
        vocab,
        tuple,
        stateKey,
        userPrompt: formatModelBUserPrompt(vocab, tuple),
        stimuli: w.stimuli,
        conditions: w.conditions,
        items: w.items.map((i) => i.id),
        verb,
        targetId: sc.targ,
        subjectId: sc.subj,
      });
    };

    for (const sc of w.scenarios) {
      emit(sc);
      const alts = VERB_PARAPHRASES[sc.verb];
      if (alts && alts.length > 0) {
        emit(sc, alts[0], "_para");
      }
    }
  }
  return out;
}

async function labelWithLlm(
  inPath: string,
  outPath: string,
  baseUrl: string,
  model: string,
  maxTokens: number,
) {
  const records: HarvestTupleRecord[] = JSON.parse(fs.readFileSync(inPath, "utf8"));
  fs.mkdirSync(path.dirname(outPath), { recursive: true });

  const doneIds = new Set<string>();
  if (fs.existsSync(outPath)) {
    for (const line of fs.readFileSync(outPath, "utf8").split("\n")) {
      if (!line.trim()) continue;
      try {
        const j = JSON.parse(line);
        if (j.tupleId) doneIds.add(j.tupleId);
      } catch {}
    }
  }

  console.log(`[label] ${model} @ ${baseUrl}: ${records.length} total, ${doneIds.size} already done`);
  let okCount = 0;
  let errCount = 0;

  for (let i = 0; i < records.length; i++) {
    const r = records[i];
    if (doneIds.has(r.tupleId)) continue;
    const t0 = performance.now();
    try {
      const res = await fetch(`${baseUrl.replace(/\/+$/, "")}/chat/completions`, {
        method: "POST",
        headers: { "Content-Type": "application/json", Authorization: "Bearer lemonade" },
        body: JSON.stringify({
          model,
          messages: [
            { role: "system", content: MODEL_B_SYSTEM_PROMPT },
            { role: "user", content: r.userPrompt },
          ],
          temperature: 0,
          max_tokens: maxTokens,
          chat_template_kwargs: { enable_thinking: false },
        }),
      });
      const body = await res.text();
      const latencyMs = Number((performance.now() - t0).toFixed(1));
      if (!res.ok) throw new Error(`HTTP ${res.status}: ${body.slice(0, 160)}`);
      const rawText = String(JSON.parse(body)?.choices?.[0]?.message?.content || "").trim();
      const parsed = validateModelBOutput(rawText, r.vocab, r.tuple);
      const row = {
        tupleId: r.tupleId,
        moduleId: r.moduleId,
        model,
        latencyMs,
        valid: parsed.ok,
        verdict: parsed.ok ? parsed.value.verdict : "parse_error",
        label: parsed.ok ? parsed.value : null,
        error: parsed.ok ? null : parsed.error,
        rawText: parsed.ok ? undefined : rawText.slice(0, 260),
      };
      fs.appendFileSync(outPath, JSON.stringify(row) + "\n");
      if (parsed.ok) okCount++;
      else errCount++;
      if ((i + 1) % 25 === 0 || i + 1 === records.length) {
        console.log(`[label:${model}] ${i + 1}/${records.length} (ok=${okCount}, err=${errCount}, last=${latencyMs}ms)`);
      }
    } catch (e: any) {
      errCount++;
      console.error(`[label:${model}] error on ${r.tupleId}: ${e?.message || e}`);
    }
  }
  console.log(`[label:${model}] DONE: ok=${okCount}, err=${errCount}`);
}

function mergeConsensus(tuplesPath: string, qwenPath: string, gemmaPath: string, karpoPath: string, outDir: string) {
  const tuples: HarvestTupleRecord[] = JSON.parse(fs.readFileSync(tuplesPath, "utf8"));
  const readJsonl = (p: string) => {
    const m = new Map<string, any>();
    if (!fs.existsSync(p)) return m;
    for (const line of fs.readFileSync(p, "utf8").split("\n")) {
      if (!line.trim()) continue;
      const j = JSON.parse(line);
      if (j.tupleId) m.set(j.tupleId, j);
    }
    return m;
  };
  const qMap = readJsonl(qwenPath);
  const gMap = readJsonl(gemmaPath);
  const kMap = readJsonl(karpoPath);

  fs.mkdirSync(outDir, { recursive: true });
  const accepted: any[] = [];
  const disagreements: any[] = [];
  const stats = { total: tuples.length, unanimous3: 0, majority2_qg: 0, majority2_qk: 0, majority2_gk: 0, dropped: 0 };

  for (const t of tuples) {
    const q = qMap.get(t.tupleId);
    const g = gMap.get(t.tupleId);
    const k = kMap.get(t.tupleId);

    const qv = q?.valid ? q.verdict : null;
    const gv = g?.valid ? g.verdict : null;
    const kv = k?.verdict ?? null;
    const kConf = Number(k?.verdictConf ?? 0);

    let chosenVerdict: string | null = null;
    let chosenLabel: ModelBOutput | null = null;
    let tier = "";

    if (qv && gv && kv && qv === gv && qv === kv) {
      chosenVerdict = qv;
      chosenLabel = q.label;
      tier = "unanimous_3";
      stats.unanimous3++;
    } else if (qv && gv && qv === gv) {
      chosenVerdict = qv;
      chosenLabel = q.label;
      tier = "majority_qwen_gemma";
      stats.majority2_qg++;
    } else if (qv && kv && qv === kv && kConf >= 0.65) {
      chosenVerdict = qv;
      chosenLabel = q.label;
      tier = "majority_qwen_karpo";
      stats.majority2_qk++;
    } else if (gv && kv && gv === kv && kConf >= 0.65) {
      chosenVerdict = gv;
      chosenLabel = g.label;
      tier = "majority_gemma_karpo";
      stats.majority2_gk++;
    } else {
      stats.dropped++;
      disagreements.push({
        tupleId: t.tupleId,
        moduleId: t.moduleId,
        category: t.category,
        verb: t.verb,
        subjectId: t.subjectId,
        targetId: t.targetId,
        qwen: qv,
        gemma: gv,
        karpo: kv ? `${kv}(p=${kConf.toFixed(2)})` : null,
      });
      continue;
    }

    const blastRadius = chosenLabel!.verdict === "matched" ? classifyBlastRadius(chosenLabel!.operations) : "none";
    accepted.push({
      schema: "tales-model-b-sft-v2",
      tupleId: t.tupleId,
      moduleId: t.moduleId,
      category: t.category,
      verdict: chosenVerdict,
      blastRadius,
      consensusTier: tier,
      karpoConf: kConf,
      karpoEffect: k?.effect ?? null,
      auditStatus: "auto-consensus-3way",
      provider: `consensus:${tier}`,
      tuple: t.tuple,
      label: chosenLabel,
      messages: [
        { role: "system", content: MODEL_B_SYSTEM_PROMPT },
        { role: "user", content: t.userPrompt },
        { role: "assistant", content: JSON.stringify(chosenLabel) },
      ],
    });
  }

  // Deterministic 90/10 train/val split stratified by module
  const train: any[] = [];
  const val: any[] = [];
  accepted.forEach((row, idx) => {
    if (idx % 10 === 9) val.push(row);
    else train.push(row);
  });

  fs.writeFileSync(path.join(outDir, "consensus_all.jsonl"), accepted.map((r) => JSON.stringify(r)).join("\n") + "\n");
  fs.writeFileSync(path.join(outDir, "consensus_train.jsonl"), train.map((r) => JSON.stringify(r)).join("\n") + "\n");
  fs.writeFileSync(path.join(outDir, "consensus_val.jsonl"), val.map((r) => JSON.stringify(r)).join("\n") + "\n");
  fs.writeFileSync(path.join(outDir, "disagreements.jsonl"), disagreements.map((r) => JSON.stringify(r)).join("\n") + "\n");

  const byVerdict: Record<string, number> = {};
  for (const r of accepted) byVerdict[r.verdict] = (byVerdict[r.verdict] || 0) + 1;
  const summary = { ...stats, accepted: accepted.length, train: train.length, val: val.length, byVerdict };
  fs.writeFileSync(path.join(outDir, "summary.json"), JSON.stringify(summary, null, 2));
  console.log("=== 3-WAY CONSENSUS MERGE SUMMARY ===");
  console.log(JSON.stringify(summary, null, 2));
}

async function main() {
  const args = process.argv.slice(2);
  const flag = (name: string) => {
    const i = args.indexOf(name);
    return i >= 0 ? args[i + 1] : "";
  };

  if (args.includes("--dump")) {
    const outPath = flag("--dump") || ".runtime/osiris-harvest-v4/tuples.json";
    const tuples = generateAllTuples();
    fs.mkdirSync(path.dirname(outPath), { recursive: true });
    fs.writeFileSync(outPath, JSON.stringify(tuples, null, 2));
    const byMod: Record<string, number> = {};
    for (const t of tuples) byMod[t.moduleId] = (byMod[t.moduleId] || 0) + 1;
    console.log(`Generated ${tuples.length} unique stateful tuples -> ${outPath}`);
    console.log(JSON.stringify(byMod, null, 2));
    return;
  }

  if (args.includes("--label")) {
    await labelWithLlm(
      flag("--in"),
      flag("--out"),
      flag("--url"),
      flag("--model"),
      Number(flag("--max-tokens") || "320"),
    );
    return;
  }

  if (args.includes("--merge")) {
    mergeConsensus(flag("--tuples"), flag("--qwen"), flag("--gemma"), flag("--karpo"), flag("--out-dir"));
    return;
  }

  console.error("Usage: --dump <path> | --label --in <tuples> --out <jsonl> --url <url> --model <id> | --merge ...");
  process.exit(1);
}

main().catch((err) => {
  console.error(err);
  process.exit(1);
});
