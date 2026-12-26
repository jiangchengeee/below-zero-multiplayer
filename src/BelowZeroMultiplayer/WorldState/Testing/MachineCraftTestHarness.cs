#if BZM_E2E
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using BelowZeroMultiplayer.WorldState;
using UnityEngine;

namespace BelowZeroMultiplayer
{
    /// <summary>
    /// Exercises the production material-consumption and pick-up path while
    /// keeping the real craft duration short enough for a dual-Unity test.
    /// </summary>
    internal static class MachineCraftTestHarness
    {
        private static string _fabricatorUid = "";
        private static TechType _recipe = TechType.None;
        private static TechType _product = TechType.None;
        private static int _productBefore;
        private static int _productAmount;
        private static Dictionary<TechType, int> _ingredients =
            new Dictionary<TechType, int>();
        private static Dictionary<TechType, int> _ingredientBefore =
            new Dictionary<TechType, int>();
        private static int _totalBefore;
        private static string _beforeState = "";

        internal static string Start(Plugin plugin, float duration)
        {
            if (plugin == null || duration <= 0f || Inventory.main == null)
                return "";
            Fabricator[] fabricators =
                UnityEngine.Object.FindObjectsOfType<Fabricator>();
            Array candidates = Enum.GetValues(typeof(TechType));
            for (int f = 0; f < fabricators.Length; f++)
            {
                Fabricator fabricator = fabricators[f];
                if (fabricator == null || fabricator.crafterLogic == null
                    || fabricator.crafterLogic.inProgress
                    || fabricator.crafterLogic.craftingTechType != TechType.None)
                    continue;
                string uid = UnityBaseMachineWorld.CrafterUid(
                    fabricator.crafterLogic);
                if (string.IsNullOrEmpty(uid)) continue;
                for (int i = 0; i < candidates.Length; i++)
                {
                    TechType recipe = (TechType)candidates.GetValue(i);
                    if (recipe == TechType.None
                        || TechData.GetEquipmentType(recipe)
                            != EquipmentType.None
                        || TechData.GetBuildable(recipe)
                        || !CrafterLogic.IsCraftRecipeUnlocked(recipe)
                        || !CrafterLogic.IsCraftRecipeFulfilled(recipe))
                        continue;
                    ReadOnlyCollection<Ingredient> raw =
                        TechData.GetIngredients(recipe);
                    if (raw == null || raw.Count == 0) continue;
                    int productAmount = TechData.GetCraftAmount(recipe);
                    if (productAmount <= 0) continue;
                    Dictionary<TechType, int> ingredients =
                        new Dictionary<TechType, int>();
                    bool invalid = false;
                    for (int n = 0; n < raw.Count; n++)
                    {
                        Ingredient ingredient = raw[n];
                        if (ingredient == null || ingredient.amount <= 0
                            || ingredient.techType == recipe)
                        {
                            invalid = true;
                            break;
                        }
                        int current;
                        ingredients.TryGetValue(
                            ingredient.techType, out current);
                        ingredients[ingredient.techType] =
                            current + ingredient.amount;
                    }
                    if (invalid) continue;
                    foreach (KeyValuePair<TechType, int> pair in ingredients)
                        if (Inventory.main.GetPickupCount(pair.Key)
                            < pair.Value)
                        {
                            invalid = true;
                            break;
                        }
                    if (invalid) continue;

                    int productBefore =
                        Inventory.main.GetPickupCount(recipe);
                    Dictionary<TechType, int> ingredientBefore =
                        new Dictionary<TechType, int>();
                    foreach (TechType tech in ingredients.Keys)
                        ingredientBefore[tech] =
                            Inventory.main.GetPickupCount(tech);
                    int totalBefore = Inventory.main.GetTotalItemCount();
                    string beforeState =
                        plugin.CapturePlayerStateForTest();
                    if (string.IsNullOrEmpty(beforeState)) continue;
                    if (!CrafterLogic.ConsumeResources(recipe)) continue;

                    // The production pick-up coroutine normally requires the
                    // player to stand by the fabricator. Keep the same native
                    // pick-up path and explicitly allow out-of-range pickup.
                    fabricator.pickupOutOfRange = true;
                    if (!fabricator.crafterLogic.Craft(recipe, duration))
                    {
                        // Duration is validated > 0, so this should only be
                        // reachable if the component changed between checks.
                        return "";
                    }
                    _fabricatorUid = uid;
                    _recipe = recipe;
                    _product = recipe;
                    _productBefore = productBefore;
                    _productAmount = productAmount;
                    _ingredients = ingredients;
                    _ingredientBefore = ingredientBefore;
                    _totalBefore = totalBefore;
                    _beforeState = beforeState;
                    return "started|" + uid + "|"
                        + ((int)recipe).ToString(
                            CultureInfo.InvariantCulture)
                        + "|" + recipe + "|"
                        + duration.ToString("R",
                            CultureInfo.InvariantCulture)
                        + "|product_before=" + productBefore.ToString(
                            CultureInfo.InvariantCulture)
                        + "|product_amount=" + productAmount.ToString(
                            CultureInfo.InvariantCulture)
                        + "|total_before=" + totalBefore.ToString(
                            CultureInfo.InvariantCulture)
                        + "|ingredients=" + IngredientSummary()
                        + "|before_state=" + beforeState;
                }
            }
            return "";
        }

        internal static string Capture(Plugin plugin)
        {
            if (string.IsNullOrEmpty(_fabricatorUid)
                || plugin == null || Inventory.main == null)
                return "";
            Fabricator fabricator = Find(_fabricatorUid);
            if (fabricator == null || fabricator.crafterLogic == null)
                return "";
            CrafterLogic logic = fabricator.crafterLogic;
            int productAfter = Inventory.main.GetPickupCount(_product);
            int productExpected = ExpectedProductCount();
            int totalAfter = Inventory.main.GetTotalItemCount();
            int totalExpected = ExpectedTotalCount();
            if (logic.inProgress
                || logic.craftingTechType != TechType.None
                || productAfter != productExpected
                || totalAfter != totalExpected)
                return "waiting|in_progress="
                    + (logic.inProgress ? "1" : "0")
                    + ";crafting=" + ((int)logic.craftingTechType)
                    + ";product_after=" + productAfter
                    + ";product_expected=" + productExpected
                    + ";total_after=" + totalAfter
                    + ";total_expected=" + totalExpected
                    + ";after_state=" + plugin.CapturePlayerStateForTest();

            string afterState = plugin.CapturePlayerStateForTest();
            if (string.IsNullOrEmpty(afterState)) return "";
            List<DurableEntityObservation> entities =
                plugin.CaptureDurableEntitiesForTest();
            int worldItems = 0;
            for (int i = 0; i < entities.Count; i++)
                if (entities[i] != null
                    && entities[i].Kind == "worlditem") worldItems++;
            return "complete|uid=" + _fabricatorUid
                + "|recipe=" + _recipe
                + "|recipe_id=" + ((int)_recipe).ToString(
                    CultureInfo.InvariantCulture)
                + "|product=" + _product
                + "|product_before=" + ProductBefore()
                + "|product_amount=" + _productAmount
                + "|product_after=" + productAfter
                + "|total_before=" + _totalBefore
                + "|total_after=" + totalAfter
                + "|ingredients=" + IngredientSummary()
                + "|worlditems=" + worldItems
                + "|before_state=" + _beforeState
                + "|after_state=" + afterState
                + "|machine=" + MachineSummary(logic);
        }

        private static string IngredientSummary()
        {
            List<TechType> keys =
                new List<TechType>(_ingredients.Keys);
            keys.Sort(delegate(TechType a, TechType b)
            {
                return ((int)a).CompareTo((int)b);
            });
            List<string> values = new List<string>();
            for (int i = 0; i < keys.Count; i++)
            {
                TechType tech = keys[i];
                values.Add(((int)tech).ToString(
                        CultureInfo.InvariantCulture)
                    + ":" + _ingredients[tech].ToString(
                        CultureInfo.InvariantCulture)
                    + ":" + _ingredientBefore[tech].ToString(
                        CultureInfo.InvariantCulture)
                    + ":" + Inventory.main.GetPickupCount(tech));
            }
            return string.Join(",", values.ToArray());
        }

        private static int ProductBefore()
        {
            return _productBefore;
        }

        private static int ExpectedProductCount()
        {
            return ProductBefore() + _productAmount;
        }

        private static int ExpectedTotalCount()
        {
            int ingredientAmount = 0;
            foreach (int amount in _ingredients.Values)
                ingredientAmount += amount;
            return _totalBefore + _productAmount - ingredientAmount;
        }

        private static Fabricator Find(string uid)
        {
            Fabricator[] fabricators =
                UnityEngine.Object.FindObjectsOfType<Fabricator>();
            for (int i = 0; i < fabricators.Length; i++)
            {
                Fabricator fabricator = fabricators[i];
                if (fabricator != null && fabricator.crafterLogic != null
                    && UnityBaseMachineWorld.CrafterUid(
                        fabricator.crafterLogic) == uid)
                    return fabricator;
            }
            return null;
        }

        private static string MachineSummary(CrafterLogic logic)
        {
            return "recipe=-1;in_progress=0;num_crafted="
                + logic.numCrafted.ToString(
                    CultureInfo.InvariantCulture);
        }
    }
}
#endif
