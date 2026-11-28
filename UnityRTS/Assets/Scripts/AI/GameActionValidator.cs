using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using UnityEngine;
using RTS.Buildings;
using RTS.Core;
using RTS.Data;
using RTS.Economy;
using RTS.Entities;
using RTS.Networking;
using RTS.Units;

namespace RTS.AI
{
    public enum AiActionType
    {
        TrainUnit,
        PlaceBuilding,
        UpgradeBuilding,
        MoveUnits,
        AttackTarget,
        AssignWorkersToResource,
        AssignWorkersToFarm,
        StopUnits
    }

    [Serializable]
    public class AiAction
    {
        public AiActionType Type;
        public UnitType UnitType;
        public BuildingType BuildingType;
        public ResourceType ResourceType;
        public Vector3 TargetPosition;
        public int TargetEntityInstanceId;
        public List<int> UnitInstanceIds = new List<int>();
    }

    [Serializable]
    public class ActionPlan
    {
        public string PlanId;
        public int PlayerId;
        public string Summary;
        public string Rationale;
        public string Posture;
        public float Confidence;
        public List<AiAction> Actions = new List<AiAction>();
    }

    [Serializable]
    public class PlanCostEstimate
    {
        public int PlayerId;
        public int TotalWood;
        public int TotalIron;
        public int TotalFood;
        public int TotalGold;
        public int CurrentPopulation;
        public int MaxPopulation;
        public int PopulationDelta;
        public int ProjectedPopulation;
        public int AvailableWorkers;
        public int RequiredConscriptedWorkers;
        public bool CanAffordResources;
        public bool HasPopulationSpace;
        public bool HasEnoughWorkers;
        public bool IsValid;
        public string FailureReason;
        public List<string> MissingPrerequisites = new List<string>();
        public List<string> Warnings = new List<string>();
    }

    /// <summary>
    /// Strict Newtonsoft.Json Vector3 converter serializing strictly as {"x":...,"y":...,"z":...}
    /// without touching UnityEngine.Vector3.normalized (which causes self-reference loops).
    /// </summary>
    public sealed class Vector3JsonConverter : JsonConverter<Vector3>
    {
        public override void WriteJson(JsonWriter writer, Vector3 value, JsonSerializer serializer)
        {
            if (float.IsNaN(value.x) || float.IsInfinity(value.x) ||
                float.IsNaN(value.y) || float.IsInfinity(value.y) ||
                float.IsNaN(value.z) || float.IsInfinity(value.z))
            {
                throw new JsonSerializationException("Vector3 contains NaN or Infinity.");
            }

            writer.WriteStartObject();
            writer.WritePropertyName("x");
            writer.WriteValue(value.x);
            writer.WritePropertyName("y");
            writer.WriteValue(value.y);
            writer.WritePropertyName("z");
            writer.WriteValue(value.z);
            writer.WriteEndObject();
        }

        public override Vector3 ReadJson(JsonReader reader, Type objectType, Vector3 existingValue, bool hasExistingValue, JsonSerializer serializer)
        {
            if (reader.TokenType != JsonToken.StartObject)
            {
                throw new JsonSerializationException($"Expected JSON object for Vector3, got {reader.TokenType}.");
            }

            bool hasX = false, hasY = false, hasZ = false;
            float x = 0f, y = 0f, z = 0f;

            while (reader.Read())
            {
                if (reader.TokenType == JsonToken.EndObject)
                {
                    if (!hasX || !hasY || !hasZ)
                    {
                        throw new JsonSerializationException("Vector3 object must contain x, y, and z properties.");
                    }
                    return new Vector3(x, y, z);
                }

                if (reader.TokenType != JsonToken.PropertyName)
                {
                    throw new JsonSerializationException($"Unexpected token {reader.TokenType} in Vector3.");
                }

                string propName = reader.Value as string;
                if (!reader.Read())
                {
                    throw new JsonSerializationException("Unexpected end of JSON while reading Vector3.");
                }

                float val = ReadFiniteFloat(reader, propName);
                switch (propName)
                {
                    case "x":
                        if (hasX) throw new JsonSerializationException("Duplicate 'x' property in Vector3.");
                        x = val;
                        hasX = true;
                        break;
                    case "y":
                        if (hasY) throw new JsonSerializationException("Duplicate 'y' property in Vector3.");
                        y = val;
                        hasY = true;
                        break;
                    case "z":
                        if (hasZ) throw new JsonSerializationException("Duplicate 'z' property in Vector3.");
                        z = val;
                        hasZ = true;
                        break;
                    default:
                        throw new JsonSerializationException($"Unknown property '{propName}' in Vector3.");
                }
            }

            throw new JsonSerializationException("Unterminated Vector3 JSON object.");
        }

        private static float ReadFiniteFloat(JsonReader reader, string propName)
        {
            if (reader.TokenType != JsonToken.Float && reader.TokenType != JsonToken.Integer)
            {
                throw new JsonSerializationException($"Property '{propName}' in Vector3 must be a finite number.");
            }

            if (!TryConvertToFiniteDouble(reader.Value, out double d))
            {
                throw new JsonSerializationException($"Property '{propName}' in Vector3 must be finite.");
            }

            float f = (float)d;
            if (float.IsNaN(f) || float.IsInfinity(f))
            {
                throw new JsonSerializationException($"Property '{propName}' in Vector3 must be finite.");
            }
            return f;
        }

        internal static bool TryConvertToFiniteDouble(object rawValue, out double value)
        {
            value = 0.0;
            if (rawValue == null)
            {
                return false;
            }

            try
            {
                if (rawValue is double d)
                {
                    value = d;
                }
                else if (rawValue is float f)
                {
                    value = f;
                }
                else if (rawValue is decimal dec)
                {
                    value = (double)dec;
                }
                else if (rawValue is System.Numerics.BigInteger bi)
                {
                    value = (double)bi;
                }
                else
                {
                    value = Convert.ToDouble(rawValue, CultureInfo.InvariantCulture);
                }
            }
            catch (InvalidCastException)
            {
                return false;
            }
            catch (OverflowException)
            {
                return false;
            }
            catch (FormatException)
            {
                return false;
            }

            return !double.IsNaN(value) && !double.IsInfinity(value);
        }
    }

    public static class AiJsonSettings
    {
        public static readonly JsonSerializerSettings StrictInput = CreateStrictInputSettings();
        public static readonly JsonSerializerSettings ResponseOutput = CreateResponseOutputSettings();

        private static JsonSerializerSettings CreateStrictInputSettings()
        {
            var settings = new JsonSerializerSettings
            {
                MissingMemberHandling = MissingMemberHandling.Error,
                FloatParseHandling = FloatParseHandling.Double,
                DateParseHandling = DateParseHandling.None
            };
            settings.Converters.Add(new StringEnumConverter { AllowIntegerValues = false });
            settings.Converters.Add(new Vector3JsonConverter());
            return settings;
        }

        private static JsonSerializerSettings CreateResponseOutputSettings()
        {
            var settings = new JsonSerializerSettings
            {
                Formatting = Formatting.None
            };
            settings.Converters.Add(new StringEnumConverter());
            settings.Converters.Add(new Vector3JsonConverter());
            return settings;
        }
    }

    /// <summary>
    /// Deterministic validator, cost estimator, and executor for AI Strategic Commander ActionPlans.
    /// - Binds <see cref="ActionPlan.PlayerId"/> unconditionally from <see cref="RtsNetworkContext.LocalPlayerId"/>.
    /// - Re-checks resources, population, tech tier, worker conscription, queues, placement, and Fog of War.
    /// - Executes approved plans strictly through <see cref="RtsCommandRouter"/> so AI commands pass
    ///   through the exact same Photon Fusion authoritative logic as human player commands.
    /// </summary>
    public static class GameActionValidator
    {
        private static RtsNetworkCatalog _cachedResourcesCatalog;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void ResetStaticState()
        {
            _cachedResourcesCatalog = null;
        }

        private static RtsNetworkCatalog ResolveCatalog()
        {
            if (RtsNetworkSession.Instance != null && RtsNetworkSession.Instance.Catalog != null)
            {
                return RtsNetworkSession.Instance.Catalog;
            }

            if (_cachedResourcesCatalog == null)
            {
                _cachedResourcesCatalog = Resources.Load<RtsNetworkCatalog>("RtsNetworkCatalog");
            }

            return _cachedResourcesCatalog;
        }

        private static readonly HashSet<string> AllowedPostures = new HashSet<string>(StringComparer.Ordinal)
        {
            "defend",
            "counter",
            "expand",
            "tech_up",
            "siege",
            "economy"
        };

        private static readonly HashSet<string> AllowedRootProperties = new HashSet<string>(StringComparer.Ordinal)
        {
            "PlanId",
            "Summary",
            "Rationale",
            "Posture",
            "Confidence",
            "Actions"
        };

        private static readonly HashSet<string> AllowedActionProperties = new HashSet<string>(StringComparer.Ordinal)
        {
            "Type",
            "UnitType",
            "BuildingType",
            "ResourceType",
            "TargetPosition",
            "TargetEntityInstanceId",
            "UnitInstanceIds"
        };

        private static readonly HashSet<string> AllowedVectorProperties = new HashSet<string>(StringComparer.Ordinal)
        {
            "x",
            "y",
            "z"
        };

        private static readonly HashSet<string> AllowedActionTypes = new HashSet<string>(Enum.GetNames(typeof(AiActionType)), StringComparer.Ordinal);
        private static readonly HashSet<string> AllowedUnitTypes = new HashSet<string>(Enum.GetNames(typeof(UnitType)), StringComparer.Ordinal);
        private static readonly HashSet<string> AllowedBuildingTypes = new HashSet<string>(Enum.GetNames(typeof(BuildingType)), StringComparer.Ordinal);
        private static readonly HashSet<string> AllowedResourceTypes = new HashSet<string>(Enum.GetNames(typeof(ResourceType)), StringComparer.Ordinal);

        /// <summary>
        /// Strictly deserializes an incoming <see cref="ActionPlan"/> JSON payload matching
        /// <c>ai/agent/schemas/action_plan.schema.json</c>. Rejects caller-supplied <c>PlayerId</c>,
        /// unknown or non-PascalCase properties, primitive type coercions, integer enums, and missing per-action required fields.
        /// </summary>
        public static ActionPlan DeserializeActionPlanStrict(string json, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(json))
            {
                error = "Request body is empty.";
                return null;
            }

            JObject root;
            try
            {
                JToken token;
                using (var sr = new StringReader(json))
                using (var reader = new JsonTextReader(sr)
                {
                    DateParseHandling = DateParseHandling.None,
                    FloatParseHandling = FloatParseHandling.Double
                })
                {
                    token = JToken.Load(reader, new JsonLoadSettings
                    {
                        DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error
                    });
                    while (reader.Read())
                    {
                    }
                }
                root = token as JObject;
                if (root == null)
                {
                    error = "ActionPlan JSON root must be an object.";
                    return null;
                }
            }
            catch (Exception ex)
            {
                error = $"Malformed JSON: {ex.Message}";
                return null;
            }

            foreach (var prop in root.Properties())
            {
                if (string.Equals(prop.Name, "PlayerId", StringComparison.OrdinalIgnoreCase))
                {
                    error = "PlayerId must not be supplied by caller.";
                    return null;
                }

                if (!AllowedRootProperties.Contains(prop.Name))
                {
                    error = $"Unknown or invalid ActionPlan property '{prop.Name}'.";
                    return null;
                }
            }

            var planIdProp = root.Property("PlanId", StringComparison.Ordinal);
            if (planIdProp == null || planIdProp.Value.Type != JTokenType.String || string.IsNullOrWhiteSpace((string)planIdProp.Value))
            {
                error = "PlanId must be a non-empty string.";
                return null;
            }

            var summaryProp = root.Property("Summary", StringComparison.Ordinal);
            if (summaryProp == null || summaryProp.Value.Type != JTokenType.String || string.IsNullOrWhiteSpace((string)summaryProp.Value))
            {
                error = "Summary must be a non-empty string.";
                return null;
            }

            var rationaleProp = root.Property("Rationale", StringComparison.Ordinal);
            if (rationaleProp != null && rationaleProp.Value.Type != JTokenType.String)
            {
                error = "Rationale must be a string.";
                return null;
            }

            var postureProp = root.Property("Posture", StringComparison.Ordinal);
            if (postureProp != null)
            {
                if (postureProp.Value.Type != JTokenType.String)
                {
                    error = "Posture must be a string.";
                    return null;
                }

                string postureValue = (string)postureProp.Value;
                if (!AllowedPostures.Contains(postureValue))
                {
                    error = $"Invalid Posture '{postureValue}'.";
                    return null;
                }
            }

            var confProp = root.Property("Confidence", StringComparison.Ordinal);
            if (confProp != null)
            {
                if (confProp.Value.Type != JTokenType.Float && confProp.Value.Type != JTokenType.Integer)
                {
                    error = "Confidence must be a number.";
                    return null;
                }

                if (!TryGetFiniteDouble(confProp.Value, out double confDouble) || confDouble < 0.0 || confDouble > 1.0)
                {
                    error = "Confidence must be a finite number between 0.0 and 1.0.";
                    return null;
                }
            }

            var actionsProp = root.Property("Actions", StringComparison.Ordinal);
            var actionsArray = actionsProp?.Value as JArray;
            if (actionsArray == null || actionsArray.Count == 0)
            {
                error = "Actions must be a non-empty array.";
                return null;
            }

            for (int i = 0; i < actionsArray.Count; i++)
            {
                var actionObj = actionsArray[i] as JObject;
                if (actionObj == null)
                {
                    error = $"Action {i} must be an object.";
                    return null;
                }

                foreach (var prop in actionObj.Properties())
                {
                    if (string.Equals(prop.Name, "PlayerId", StringComparison.OrdinalIgnoreCase))
                    {
                        error = "PlayerId must not be supplied by caller.";
                        return null;
                    }

                    if (!AllowedActionProperties.Contains(prop.Name))
                    {
                        error = $"Action {i}: Unknown or invalid property '{prop.Name}'.";
                        return null;
                    }
                }

                var typeProp = actionObj.Property("Type", StringComparison.Ordinal);
                if (typeProp == null || typeProp.Value.Type != JTokenType.String || !AllowedActionTypes.Contains((string)typeProp.Value))
                {
                    error = $"Action {i}: Type must be a valid AiActionType string.";
                    return null;
                }

                var unitTypeProp = actionObj.Property("UnitType", StringComparison.Ordinal);
                if (unitTypeProp != null && (unitTypeProp.Value.Type != JTokenType.String || !AllowedUnitTypes.Contains((string)unitTypeProp.Value)))
                {
                    error = $"Action {i}: UnitType must be a valid UnitType string.";
                    return null;
                }

                var buildingTypeProp = actionObj.Property("BuildingType", StringComparison.Ordinal);
                if (buildingTypeProp != null && (buildingTypeProp.Value.Type != JTokenType.String || !AllowedBuildingTypes.Contains((string)buildingTypeProp.Value)))
                {
                    error = $"Action {i}: BuildingType must be a valid BuildingType string.";
                    return null;
                }

                var resourceTypeProp = actionObj.Property("ResourceType", StringComparison.Ordinal);
                if (resourceTypeProp != null && (resourceTypeProp.Value.Type != JTokenType.String || !AllowedResourceTypes.Contains((string)resourceTypeProp.Value)))
                {
                    error = $"Action {i}: ResourceType must be a valid ResourceType string.";
                    return null;
                }

                var targetIdProp = actionObj.Property("TargetEntityInstanceId", StringComparison.Ordinal);
                if (targetIdProp != null && !TryGetInt32(targetIdProp.Value, out _))
                {
                    error = $"Action {i}: TargetEntityInstanceId must be a 32-bit integer.";
                    return null;
                }

                var unitIdsProp = actionObj.Property("UnitInstanceIds", StringComparison.Ordinal);
                if (unitIdsProp != null)
                {
                    if (unitIdsProp.Value.Type != JTokenType.Array)
                    {
                        error = $"Action {i}: UnitInstanceIds must be an array of integers.";
                        return null;
                    }

                    var idArray = (JArray)unitIdsProp.Value;
                    for (int j = 0; j < idArray.Count; j++)
                    {
                        if (!TryGetInt32(idArray[j], out _))
                        {
                            error = $"Action {i}: UnitInstanceIds must contain only 32-bit integers.";
                            return null;
                        }
                    }
                }

                var targetPosProp = actionObj.Property("TargetPosition", StringComparison.Ordinal);
                if (targetPosProp != null && !ValidateVector3JObject(i, targetPosProp.Value, out string vecErr))
                {
                    error = vecErr;
                    return null;
                }
            }

            ActionPlan plan;
            try
            {
                plan = JsonConvert.DeserializeObject<ActionPlan>(json, AiJsonSettings.StrictInput);
            }
            catch (Exception ex)
            {
                error = $"Schema validation failed: {ex.Message}";
                return null;
            }

            if (plan == null)
            {
                error = "ActionPlan deserialized to null.";
                return null;
            }

            if (string.IsNullOrWhiteSpace(plan.PlanId))
            {
                error = "PlanId must be a non-empty string.";
                return null;
            }

            if (string.IsNullOrWhiteSpace(plan.Summary))
            {
                error = "Summary must be a non-empty string.";
                return null;
            }

            if (postureProp != null && !AllowedPostures.Contains(plan.Posture))
            {
                error = $"Invalid Posture '{plan.Posture}'.";
                return null;
            }

            if (confProp != null &&
                (float.IsNaN(plan.Confidence) || float.IsInfinity(plan.Confidence) ||
                 plan.Confidence < 0f || plan.Confidence > 1f))
            {
                error = "Confidence must be between 0.0 and 1.0.";
                return null;
            }

            if (plan.Actions == null || plan.Actions.Count != actionsArray.Count)
            {
                error = "Actions must be a non-empty array.";
                return null;
            }

            for (int i = 0; i < plan.Actions.Count; i++)
            {
                var action = plan.Actions[i];
                var actionObj = (JObject)actionsArray[i];
                if (action == null)
                {
                    error = $"Action {i} must be an object.";
                    return null;
                }

                if (!ValidateActionJsonSchemaRequirements(i, action, actionObj, out string actionErr))
                {
                    error = actionErr;
                    return null;
                }
            }

            plan.PlayerId = RtsNetworkContext.LocalPlayerId;
            return plan;
        }

        private static bool TryGetFiniteDouble(JToken token, out double value)
        {
            value = 0.0;
            if (!(token is JValue jv))
            {
                return false;
            }

            if (jv.Type != JTokenType.Float && jv.Type != JTokenType.Integer)
            {
                return false;
            }

            return Vector3JsonConverter.TryConvertToFiniteDouble(jv.Value, out value);
        }

        private static bool TryGetInt32(JToken token, out int value)
        {
            value = 0;
            if (!(token is JValue jv) || jv.Type != JTokenType.Integer || jv.Value == null)
            {
                return false;
            }

            if (jv.Value is System.Numerics.BigInteger)
            {
                return false;
            }

            try
            {
                long l = Convert.ToInt64(jv.Value, CultureInfo.InvariantCulture);
                if (l < int.MinValue || l > int.MaxValue)
                {
                    return false;
                }

                value = (int)l;
                return true;
            }
            catch (InvalidCastException)
            {
                return false;
            }
            catch (OverflowException)
            {
                return false;
            }
        }

        private static bool ValidateVector3JObject(int actionIndex, JToken token, out string error)
        {
            error = null;
            var vecObj = token as JObject;
            if (vecObj == null)
            {
                error = $"Action {actionIndex}: TargetPosition must be an object.";
                return false;
            }

            foreach (var prop in vecObj.Properties())
            {
                if (!AllowedVectorProperties.Contains(prop.Name))
                {
                    error = $"Action {actionIndex}: Unknown property '{prop.Name}' in TargetPosition.";
                    return false;
                }

                if (prop.Value.Type != JTokenType.Float && prop.Value.Type != JTokenType.Integer)
                {
                    error = $"Action {actionIndex}: TargetPosition.{prop.Name} must be a finite number.";
                    return false;
                }

                if (!TryGetFiniteDouble(prop.Value, out double d))
                {
                    error = $"Action {actionIndex}: TargetPosition.{prop.Name} must be finite.";
                    return false;
                }

                float f = (float)d;
                if (float.IsNaN(f) || float.IsInfinity(f))
                {
                    error = $"Action {actionIndex}: TargetPosition.{prop.Name} must be finite.";
                    return false;
                }
            }

            if (vecObj.Property("x", StringComparison.Ordinal) == null ||
                vecObj.Property("y", StringComparison.Ordinal) == null ||
                vecObj.Property("z", StringComparison.Ordinal) == null)
            {
                error = $"Action {actionIndex}: TargetPosition must contain x, y, and z properties.";
                return false;
            }

            return true;
        }

        private static bool ValidateActionJsonSchemaRequirements(int index, AiAction action, JObject obj, out string error)
        {
            error = null;
            switch (action.Type)
            {
                case AiActionType.TrainUnit:
                    if (obj.Property("UnitType") == null)
                    {
                        error = $"Action {index}: TrainUnit requires UnitType.";
                        return false;
                    }
                    return true;

                case AiActionType.PlaceBuilding:
                    if (obj.Property("BuildingType") == null || obj.Property("TargetPosition") == null)
                    {
                        error = $"Action {index}: PlaceBuilding requires BuildingType and TargetPosition.";
                        return false;
                    }
                    return true;

                case AiActionType.UpgradeBuilding:
                    if (obj.Property("BuildingType") == null)
                    {
                        error = $"Action {index}: UpgradeBuilding requires BuildingType.";
                        return false;
                    }
                    return true;

                case AiActionType.MoveUnits:
                    if (obj.Property("TargetPosition") == null || action.UnitInstanceIds == null || action.UnitInstanceIds.Count == 0)
                    {
                        error = $"Action {index}: MoveUnits requires non-empty UnitInstanceIds and TargetPosition.";
                        return false;
                    }
                    return true;

                case AiActionType.AttackTarget:
                    if (action.UnitInstanceIds == null || action.UnitInstanceIds.Count == 0 ||
                        obj.Property("TargetEntityInstanceId") == null || action.TargetEntityInstanceId == 0)
                    {
                        error = $"Action {index}: AttackTarget requires non-empty UnitInstanceIds and non-zero TargetEntityInstanceId.";
                        return false;
                    }
                    return true;

                case AiActionType.AssignWorkersToResource:
                    if (action.UnitInstanceIds == null || action.UnitInstanceIds.Count == 0 || obj.Property("ResourceType") == null)
                    {
                        error = $"Action {index}: AssignWorkersToResource requires non-empty UnitInstanceIds and ResourceType.";
                        return false;
                    }
                    return true;

                case AiActionType.AssignWorkersToFarm:
                    if (action.UnitInstanceIds == null || action.UnitInstanceIds.Count == 0)
                    {
                        error = $"Action {index}: AssignWorkersToFarm requires non-empty UnitInstanceIds.";
                        return false;
                    }
                    return true;

                case AiActionType.StopUnits:
                    if (action.UnitInstanceIds == null || action.UnitInstanceIds.Count == 0)
                    {
                        error = $"Action {index}: StopUnits requires non-empty UnitInstanceIds.";
                        return false;
                    }
                    return true;

                default:
                    error = $"Action {index}: Unsupported AiActionType '{action.Type}'.";
                    return false;
            }
        }

        /// <summary>
        /// Dry-run cost and prerequisite estimator for an <see cref="ActionPlan"/>.
        /// Binds <c>plan.PlayerId</c> from <see cref="RtsNetworkContext.LocalPlayerId"/> and never mutates game state.
        /// </summary>
        public static PlanCostEstimate EstimatePlanCost(ActionPlan plan)
        {
            if (plan != null)
            {
                plan.PlayerId = RtsNetworkContext.LocalPlayerId;
            }

            SimulatePlan(plan, checkGameplayControl: false, collectAllDiagnostics: true, out PlanCostEstimate estimate, out _);
            return estimate;
        }

        /// <summary>
        /// Validates every action in <paramref name="plan"/> deterministically for the local player.
        /// Binds <c>plan.PlayerId</c> from <see cref="RtsNetworkContext.LocalPlayerId"/> on entry.
        /// </summary>
        public static bool ValidatePlan(ActionPlan plan, out string failureReason)
        {
            if (plan != null)
            {
                plan.PlayerId = RtsNetworkContext.LocalPlayerId;
            }

            return SimulatePlan(plan, checkGameplayControl: true, collectAllDiagnostics: false, out _, out failureReason);
        }

        /// <summary>
        /// Validates and executes an approved ActionPlan through the unified authoritative <see cref="RtsCommandRouter"/>.
        /// Binds <c>plan.PlayerId</c> from <see cref="RtsNetworkContext.LocalPlayerId"/> on entry.
        /// </summary>
        public static bool ExecuteApprovedPlan(ActionPlan plan, out List<string> results)
        {
            results = new List<string>();
            if (plan != null)
            {
                plan.PlayerId = RtsNetworkContext.LocalPlayerId;
            }

            if (!ValidatePlan(plan, out string reason))
            {
                results.Add($"Validation failed: {reason}");
                return false;
            }

            var catalog = ResolveCatalog();
            bool allOk = true;

            // Execute non-conscripting orders (worker assignments, movement, attacks, buildings) before
            // TrainUnit so worker conscription never despawns a worker referenced by another action in this plan.
            var orderedIndices = new List<int>(plan.Actions.Count);
            for (int i = 0; i < plan.Actions.Count; i++)
            {
                if (plan.Actions[i].Type != AiActionType.TrainUnit) orderedIndices.Add(i);
            }
            for (int i = 0; i < plan.Actions.Count; i++)
            {
                if (plan.Actions[i].Type == AiActionType.TrainUnit) orderedIndices.Add(i);
            }

            for (int k = 0; k < orderedIndices.Count; k++)
            {
                var action = plan.Actions[orderedIndices[k]];
                string msg = "";
                bool ok = false;

                switch (action.Type)
                {
                    case AiActionType.TrainUnit:
                    {
                        var building = FindTrainerBuilding(plan.PlayerId, action.UnitType, null, null);
                        UnitData uData = building != null ? ResolveUnitData(building, action.UnitType, catalog) : (catalog != null ? catalog.GetUnitData(action.UnitType) : null);
                        if (building != null && uData != null)
                            ok = RtsCommandRouter.RequestTrainUnit(plan.PlayerId, building, uData, out msg);
                        else
                            msg = $"No operational building can train {action.UnitType}";
                        break;
                    }
                    case AiActionType.PlaceBuilding:
                    {
                        BuildingData bData = catalog != null ? catalog.GetBuildingData(action.BuildingType, 1) : null;
                        if (bData != null && bData.Tier == 1 && bData.Prefab != null)
                        {
                            Vector3 snappedPos = new Vector3(
                                action.TargetPosition.x,
                                EstimatePrefabPivotToBottom(bData.Prefab),
                                action.TargetPosition.z);
                            ok = RtsCommandRouter.RequestPlaceBuilding(plan.PlayerId, bData, snappedPos, Quaternion.identity, out msg);
                        }
                        else
                            msg = $"Tier-1 BuildingData missing for {action.BuildingType}";
                        break;
                    }
                    case AiActionType.UpgradeBuilding:
                    {
                        var building = FindUpgradeableBuilding(plan.PlayerId, action.BuildingType, null);
                        if (building != null)
                            ok = RtsCommandRouter.RequestUpgradeBuilding(plan.PlayerId, building, out msg);
                        else
                            msg = $"No upgradeable {action.BuildingType} found";
                        break;
                    }
                    case AiActionType.MoveUnits:
                    {
                        var units = ResolveUnits(plan.PlayerId, action.UnitInstanceIds);
                        ok = RtsCommandRouter.RequestMoveUnits(plan.PlayerId, units, action.TargetPosition, Vector3.forward, 5, false, out msg);
                        break;
                    }
                    case AiActionType.AttackTarget:
                    {
                        var units = ResolveUnits(plan.PlayerId, action.UnitInstanceIds);
                        var target = FindEntityByInstanceId(action.TargetEntityInstanceId);
                        ok = RtsCommandRouter.RequestAttackTarget(plan.PlayerId, units, target, out msg);
                        break;
                    }
                    case AiActionType.AssignWorkersToResource:
                    {
                        var units = ResolveUnits(plan.PlayerId, action.UnitInstanceIds);
                        ok = RtsCommandRouter.RequestAssignToNearestResource(plan.PlayerId, units, action.ResourceType, out msg);
                        break;
                    }
                    case AiActionType.AssignWorkersToFarm:
                    {
                        var units = ResolveUnits(plan.PlayerId, action.UnitInstanceIds);
                        ok = RtsCommandRouter.RequestAssignToNearestFarm(plan.PlayerId, units, out msg);
                        break;
                    }
                    case AiActionType.StopUnits:
                    {
                        var units = ResolveUnits(plan.PlayerId, action.UnitInstanceIds);
                        ok = RtsCommandRouter.RequestStopUnits(plan.PlayerId, units, out msg);
                        break;
                    }
                }

                results.Add(msg);
                if (!ok) allOk = false;
            }

            return allOk;
        }

        private static bool SimulatePlan(
            ActionPlan plan,
            bool checkGameplayControl,
            bool collectAllDiagnostics,
            out PlanCostEstimate estimate,
            out string failureReason)
        {
            failureReason = null;
            int localPlayerId = RtsNetworkContext.LocalPlayerId;
            estimate = new PlanCostEstimate
            {
                PlayerId = localPlayerId,
                CanAffordResources = true,
                HasPopulationSpace = true,
                HasEnoughWorkers = true,
                IsValid = false
            };

            if (plan == null || plan.Actions == null || plan.Actions.Count == 0)
            {
                return Fail(estimate, "ActionPlan is empty", out failureReason);
            }

            plan.PlayerId = localPlayerId;

            if (!string.IsNullOrEmpty(plan.Posture) && !AllowedPostures.Contains(plan.Posture))
            {
                return Fail(estimate, $"Invalid Posture '{plan.Posture}'", out failureReason);
            }

            if (float.IsNaN(plan.Confidence) || float.IsInfinity(plan.Confidence) ||
                plan.Confidence < 0f || plan.Confidence > 1f)
            {
                return Fail(estimate, "Confidence must be between 0.0 and 1.0", out failureReason);
            }

            if (checkGameplayControl && !RtsNetworkContext.IsGameplayControlEnabled)
            {
                return Fail(estimate, "Gameplay control is not active", out failureReason);
            }

            if (MatchManager.Instance != null && MatchManager.Instance.IsMatchOver)
            {
                return Fail(estimate, "Match has already ended", out failureReason);
            }

            var economy = PlayerEconomy.GetForPlayer(localPlayerId);
            if (economy == null || economy.OwnerPlayerId != localPlayerId)
            {
                return Fail(estimate, $"No PlayerEconomy found for player {localPlayerId}", out failureReason);
            }

            int projectedWood = economy.GetResource(ResourceType.Wood);
            int projectedIron = economy.GetResource(ResourceType.Iron);
            int projectedFood = economy.GetResource(ResourceType.Food);
            int projectedGold = economy.GetResource(ResourceType.Gold);
            int projectedPop = economy.CurrentPopulation;
            int maxPop = economy.MaxPopulation;
            int techTier = economy.TechTier;
            int availableWorkers = CountLivingNonConscriptedWorkers(localPlayerId);

            estimate.CurrentPopulation = projectedPop;
            estimate.MaxPopulation = maxPop;
            estimate.ProjectedPopulation = projectedPop;
            estimate.AvailableWorkers = availableWorkers;

            var catalog = ResolveCatalog();
            var fog = FogOfWarManager.Instance;
            float mapHalfExtent = fog != null ? fog.MapHalfExtent : 120f;

            var simulatedExtraQueued = new Dictionary<int, int>();
            var simulatedUpgradingIds = new HashSet<int>();
            var simulatedPlacements = new List<(Vector3 center, Vector3 extents)>();
            var simulatedAssignedUnitIds = new HashSet<int>();

            for (int i = 0; i < plan.Actions.Count; i++)
            {
                var action = plan.Actions[i];
                if (action == null)
                {
                    return Fail(estimate, $"Action {i}: action entry is null", out failureReason);
                }

                if (!Enum.IsDefined(typeof(AiActionType), action.Type))
                {
                    return Fail(estimate, $"Action {i}: invalid AiActionType", out failureReason);
                }

                switch (action.Type)
                {
                    case AiActionType.TrainUnit:
                    {
                        if (!Enum.IsDefined(typeof(UnitType), action.UnitType))
                        {
                            if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: invalid UnitType", out failureReason))
                                return false;
                            break;
                        }

                        var trainer = FindTrainerBuilding(localPlayerId, action.UnitType, simulatedExtraQueued, simulatedUpgradingIds);
                        UnitData uData = trainer != null
                            ? ResolveUnitData(trainer, action.UnitType, catalog)
                            : (catalog != null ? catalog.GetUnitData(action.UnitType) : null);

                        if (uData == null)
                        {
                            if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: UnitData missing for {action.UnitType}", out failureReason))
                                return false;
                            break;
                        }

                        AddCostToEstimate(estimate, uData.Cost);
                        bool afforded = CheckAndDeduct(ref projectedWood, ref projectedIron, ref projectedFood, ref projectedGold, uData.Cost, deductOnFailure: collectAllDiagnostics);
                        if (!afforded)
                        {
                            estimate.CanAffordResources = false;
                            if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: insufficient resources for {uData.UnitName}", out failureReason))
                                return false;
                        }

                        if (trainer == null)
                        {
                            if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: no operational building with queue space can train {action.UnitType}", out failureReason))
                                return false;
                        }
                        else
                        {
                            int trainerId = trainer.GetInstanceID();
                            simulatedExtraQueued[trainerId] = GetDictValue(simulatedExtraQueued, trainerId) + 1;
                        }

                        if (techTier < uData.RequiredTier)
                        {
                            if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: {uData.UnitName} requires Tech Tier {uData.RequiredTier}", out failureReason))
                                return false;
                        }

                        bool requiresWorker = trainer != null ? trainer.RequiresWorkerToTrain : action.UnitType != UnitType.Worker;
                        if (requiresWorker)
                        {
                            int workersNeeded = Mathf.Max(1, uData.WorkerCost);
                            estimate.RequiredConscriptedWorkers += workersNeeded;

                            if (availableWorkers < workersNeeded)
                            {
                                estimate.HasEnoughWorkers = false;
                                if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: {uData.UnitName} requires {workersNeeded} worker(s), only {availableWorkers} available", out failureReason))
                                    return false;
                            }
                            else
                            {
                                availableWorkers -= workersNeeded;
                            }

                            int extraPop = Mathf.Max(0, uData.PopulationCost - workersNeeded);
                            if (extraPop > 0 && projectedPop + extraPop > maxPop)
                            {
                                estimate.HasPopulationSpace = false;
                                if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: population cap reached ({projectedPop + extraPop}/{maxPop})", out failureReason))
                                    return false;
                            }
                            projectedPop += extraPop;
                            estimate.PopulationDelta += extraPop;
                        }
                        else
                        {
                            if (projectedPop + uData.PopulationCost > maxPop)
                            {
                                estimate.HasPopulationSpace = false;
                                if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: population cap reached ({projectedPop + uData.PopulationCost}/{maxPop})", out failureReason))
                                    return false;
                            }
                            projectedPop += uData.PopulationCost;
                            estimate.PopulationDelta += uData.PopulationCost;
                        }

                        break;
                    }

                    case AiActionType.PlaceBuilding:
                    {
                        if (!Enum.IsDefined(typeof(BuildingType), action.BuildingType))
                        {
                            if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: invalid BuildingType", out failureReason))
                                return false;
                            break;
                        }

                        BuildingData bData = catalog != null ? catalog.GetBuildingData(action.BuildingType, 1) : null;
                        if (bData == null || bData.Tier != 1 || bData.Prefab == null)
                        {
                            if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: Tier-1 BuildingData missing for {action.BuildingType}", out failureReason))
                                return false;
                            break;
                        }

                        AddCostToEstimate(estimate, bData.Cost);
                        if (!CheckAndDeduct(ref projectedWood, ref projectedIron, ref projectedFood, ref projectedGold, bData.Cost, deductOnFailure: collectAllDiagnostics))
                        {
                            estimate.CanAffordResources = false;
                            if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: insufficient resources for {bData.BuildingName}", out failureReason))
                                return false;
                        }

                        if (techTier < bData.RequiredTier)
                        {
                            if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: {bData.BuildingName} requires Tech Tier {bData.RequiredTier}", out failureReason))
                                return false;
                        }

                        if (!IsFiniteVector(action.TargetPosition))
                        {
                            if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: TargetPosition is not finite", out failureReason))
                                return false;
                            break;
                        }

                        Vector3 pos = action.TargetPosition;
                        Vector3 extents = EstimatePrefabExtents(bData.Prefab);
                        if (Mathf.Abs(pos.x) + extents.x > mapHalfExtent || Mathf.Abs(pos.z) + extents.z > mapHalfExtent)
                        {
                            if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: building placement is outside map bounds", out failureReason))
                                return false;
                        }

                        if (fog != null && fog.IsEnabled)
                        {
                            bool explored = fog.IsExplored(pos)
                                && fog.IsExplored(new Vector3(pos.x - extents.x, pos.y, pos.z - extents.z))
                                && fog.IsExplored(new Vector3(pos.x + extents.x, pos.y, pos.z - extents.z))
                                && fog.IsExplored(new Vector3(pos.x - extents.x, pos.y, pos.z + extents.z))
                                && fog.IsExplored(new Vector3(pos.x + extents.x, pos.y, pos.z + extents.z));
                            if (!explored)
                            {
                                if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: placement location is unexplored in Fog of War", out failureReason))
                                    return false;
                            }
                        }

                        Vector3 checkCenter = new Vector3(pos.x, extents.y, pos.z);
                        if (HasPlacementOverlap(checkCenter, extents, simulatedPlacements))
                        {
                            if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: placement overlaps an existing building, resource node, or planned building", out failureReason))
                                return false;
                        }

                        simulatedPlacements.Add((checkCenter, extents));
                        break;
                    }

                    case AiActionType.UpgradeBuilding:
                    {
                        if (!Enum.IsDefined(typeof(BuildingType), action.BuildingType))
                        {
                            if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: invalid BuildingType", out failureReason))
                                return false;
                            break;
                        }

                        var building = FindUpgradeableBuilding(localPlayerId, action.BuildingType, simulatedUpgradingIds);
                        if (building == null)
                        {
                            if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: no constructed upgradeable {action.BuildingType} found", out failureReason))
                                return false;
                            break;
                        }

                        BuildingData target = building.UpgradeTarget;
                        AddCostToEstimate(estimate, target.Cost);

                        if (!CheckAndDeduct(ref projectedWood, ref projectedIron, ref projectedFood, ref projectedGold, target.Cost, deductOnFailure: collectAllDiagnostics))
                        {
                            estimate.CanAffordResources = false;
                            if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: insufficient resources to upgrade {action.BuildingType}", out failureReason))
                                return false;
                        }

                        if (techTier < target.RequiredTier)
                        {
                            if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: upgrade to {target.BuildingName} requires Tech Tier {target.RequiredTier}", out failureReason))
                                return false;
                        }

                        simulatedUpgradingIds.Add(building.GetInstanceID());
                        break;
                    }

                    case AiActionType.AttackTarget:
                    {
                        if (action.UnitInstanceIds == null || action.UnitInstanceIds.Count == 0)
                        {
                            if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: AttackTarget requires non-empty UnitInstanceIds", out failureReason))
                                return false;
                        }
                        else
                        {
                            var units = ResolveUnits(localPlayerId, action.UnitInstanceIds);
                            if (units.Count == 0)
                            {
                                if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: no alive friendly units matched UnitInstanceIds", out failureReason))
                                    return false;
                            }
                            else if (!TryClaimUnitOrders(units, simulatedAssignedUnitIds))
                            {
                                if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: unit(s) already assigned by an earlier action in this plan; each unit may only receive one order per plan", out failureReason))
                                    return false;
                            }
                        }

                        if (action.TargetEntityInstanceId == 0)
                        {
                            if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: TargetEntityInstanceId must be non-zero", out failureReason))
                                return false;
                            break;
                        }

                        var target = FindEntityByInstanceId(action.TargetEntityInstanceId);
                        if (target == null || !target.IsAlive)
                        {
                            if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: target entity {action.TargetEntityInstanceId} does not exist or is dead", out failureReason))
                                return false;
                            break;
                        }

                        if (!target.IsEnemyOf(localPlayerId))
                        {
                            if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: target entity {action.TargetEntityInstanceId} is not an enemy", out failureReason))
                                return false;
                            break;
                        }

                        if (!VisibilityService.CanSeeEntity(target, localPlayerId, fog))
                        {
                            if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: target is not visible through Fog of War", out failureReason))
                                return false;
                        }

                        break;
                    }

                    case AiActionType.MoveUnits:
                    {
                        if (action.UnitInstanceIds == null || action.UnitInstanceIds.Count == 0)
                        {
                            if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: MoveUnits requires non-empty UnitInstanceIds", out failureReason))
                                return false;
                        }
                        else
                        {
                            var units = ResolveUnits(localPlayerId, action.UnitInstanceIds);
                            if (units.Count == 0)
                            {
                                if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: no alive friendly units matched UnitInstanceIds", out failureReason))
                                    return false;
                            }
                            else if (!TryClaimUnitOrders(units, simulatedAssignedUnitIds))
                            {
                                if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: unit(s) already assigned by an earlier action in this plan; each unit may only receive one order per plan", out failureReason))
                                    return false;
                            }
                        }

                        if (!IsFiniteVector(action.TargetPosition))
                        {
                            if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: TargetPosition is not finite", out failureReason))
                                return false;
                            break;
                        }

                        if (Mathf.Abs(action.TargetPosition.x) > mapHalfExtent || Mathf.Abs(action.TargetPosition.z) > mapHalfExtent)
                        {
                            if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: TargetPosition is outside map bounds", out failureReason))
                                return false;
                        }

                        break;
                    }

                    case AiActionType.StopUnits:
                    {
                        if (action.UnitInstanceIds == null || action.UnitInstanceIds.Count == 0)
                        {
                            if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: StopUnits requires non-empty UnitInstanceIds", out failureReason))
                                return false;
                            break;
                        }

                        var units = ResolveUnits(localPlayerId, action.UnitInstanceIds);
                        if (units.Count == 0)
                        {
                            if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: no alive friendly units matched UnitInstanceIds", out failureReason))
                                return false;
                        }
                        else if (!TryClaimUnitOrders(units, simulatedAssignedUnitIds))
                        {
                            if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: unit(s) already assigned by an earlier action in this plan; each unit may only receive one order per plan", out failureReason))
                                return false;
                        }
                        break;
                    }

                    case AiActionType.AssignWorkersToResource:
                    {
                        if (!Enum.IsDefined(typeof(ResourceType), action.ResourceType))
                        {
                            if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: invalid ResourceType", out failureReason))
                                return false;
                            break;
                        }

                        if (action.UnitInstanceIds == null || action.UnitInstanceIds.Count == 0)
                        {
                            if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: AssignWorkersToResource requires non-empty UnitInstanceIds", out failureReason))
                                return false;
                        }
                        else
                        {
                            var units = ResolveUnits(localPlayerId, action.UnitInstanceIds);
                            int eligibleWorkers = CountEligibleWorkers(units);
                            if (eligibleWorkers == 0 || availableWorkers <= 0)
                            {
                                if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: no available non-conscripted worker in UnitInstanceIds", out failureReason))
                                    return false;
                            }
                            else if (!TryClaimUnitOrders(units, simulatedAssignedUnitIds))
                            {
                                if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: worker(s) already assigned by an earlier action in this plan; split idle_worker_ids into disjoint subsets", out failureReason))
                                    return false;
                            }
                        }

                        if (!HasAvailableResourceNode(action.ResourceType, localPlayerId, fog))
                        {
                            if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: no explored {action.ResourceType} resource node with open slots", out failureReason))
                                return false;
                        }
                        break;
                    }

                    case AiActionType.AssignWorkersToFarm:
                    {
                        if (action.UnitInstanceIds == null || action.UnitInstanceIds.Count == 0)
                        {
                            if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: AssignWorkersToFarm requires non-empty UnitInstanceIds", out failureReason))
                                return false;
                        }
                        else
                        {
                            var units = ResolveUnits(localPlayerId, action.UnitInstanceIds);
                            int eligibleWorkers = CountEligibleWorkers(units);
                            if (eligibleWorkers == 0 || availableWorkers <= 0)
                            {
                                if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: no available non-conscripted worker in UnitInstanceIds", out failureReason))
                                    return false;
                            }
                            else if (!TryClaimUnitOrders(units, simulatedAssignedUnitIds))
                            {
                                if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: worker(s) already assigned by an earlier action in this plan; split idle_worker_ids into disjoint subsets", out failureReason))
                                    return false;
                            }
                        }

                        if (!HasAvailableFarm(localPlayerId))
                        {
                            if (!RecordOrFail(collectAllDiagnostics, estimate, $"Action {i}: no operational farm with available slots", out failureReason))
                                return false;
                        }
                        break;
                    }
                }
            }

            estimate.ProjectedPopulation = projectedPop;
            estimate.IsValid = estimate.MissingPrerequisites.Count == 0;
            if (!estimate.IsValid)
            {
                estimate.FailureReason = estimate.MissingPrerequisites[0];
                failureReason = estimate.FailureReason;
            }
            return estimate.IsValid;
        }

        private static bool Fail(PlanCostEstimate estimate, string reason, out string failureReason)
        {
            failureReason = reason;
            estimate.IsValid = false;
            estimate.FailureReason = reason;
            estimate.MissingPrerequisites.Add(reason);
            return false;
        }

        private static bool RecordOrFail(bool collectAllDiagnostics, PlanCostEstimate estimate, string reason, out string failureReason)
        {
            estimate.MissingPrerequisites.Add(reason);
            if (string.IsNullOrEmpty(estimate.FailureReason))
            {
                estimate.FailureReason = reason;
            }

            if (!collectAllDiagnostics)
            {
                failureReason = reason;
                estimate.IsValid = false;
                return false;
            }

            failureReason = null;
            return true;
        }

        private static void AddCostToEstimate(PlanCostEstimate estimate, ResourceCost cost)
        {
            if (cost == null) return;
            estimate.TotalWood += cost.Wood;
            estimate.TotalIron += cost.Iron;
            estimate.TotalFood += cost.Food;
            estimate.TotalGold += cost.Gold;
        }

        private static bool CheckAndDeduct(ref int w, ref int i, ref int f, ref int g, ResourceCost cost, bool deductOnFailure = false)
        {
            if (cost == null) return true;
            bool ok = w >= cost.Wood && i >= cost.Iron && f >= cost.Food && g >= cost.Gold;
            if (!ok && !deductOnFailure) return false;
            w -= cost.Wood;
            i -= cost.Iron;
            f -= cost.Food;
            g -= cost.Gold;
            return ok;
        }

        private static int CountLivingNonConscriptedWorkers(int playerId)
        {
            int count = 0;
            var workers = EntityRegistry.AllWorkers;
            for (int i = 0; i < workers.Count; i++)
            {
                var w = workers[i];
                if (w != null && w.IsAlive && !w.IsConscripted && w.gameObject.activeInHierarchy && w.BelongsTo(playerId))
                {
                    count++;
                }
            }
            return count;
        }

        private static int CountEligibleWorkers(List<UnitController> units)
        {
            int count = 0;
            for (int i = 0; i < units.Count; i++)
            {
                if (units[i] is WorkerController w && !w.IsConscripted)
                {
                    count++;
                }
            }
            return count;
        }

        private static bool TryClaimUnitOrders(List<UnitController> units, HashSet<int> assignedUnitIds)
        {
            if (units == null || assignedUnitIds == null)
            {
                return true;
            }

            for (int i = 0; i < units.Count; i++)
            {
                if (units[i] != null && assignedUnitIds.Contains(units[i].GetInstanceID()))
                {
                    return false;
                }
            }

            for (int i = 0; i < units.Count; i++)
            {
                if (units[i] != null)
                {
                    assignedUnitIds.Add(units[i].GetInstanceID());
                }
            }

            return true;
        }

        private static int GetDictValue(Dictionary<int, int> dict, int key)
        {
            return dict != null && dict.TryGetValue(key, out int val) ? val : 0;
        }

        private static UnitData ResolveUnitData(BuildingController building, UnitType unitType, RtsNetworkCatalog catalog)
        {
            var trainable = building?.BuildingData?.TrainableUnits;
            if (trainable != null)
            {
                for (int i = 0; i < trainable.Length; i++)
                {
                    if (trainable[i] != null && trainable[i].Type == unitType)
                        return trainable[i];
                }
            }
            return catalog != null ? catalog.GetUnitData(unitType) : null;
        }

        private static BuildingController FindTrainerBuilding(
            int playerId,
            UnitType unitType,
            Dictionary<int, int> simulatedExtraQueued,
            HashSet<int> simulatedUpgradingIds)
        {
            var buildings = EntityRegistry.AllBuildings;
            for (int i = 0; i < buildings.Count; i++)
            {
                var b = buildings[i];
                if (b == null || !b.IsAlive || !b.CanTrainUnits || !b.BelongsTo(playerId)) continue;
                if (b.IsUpgrading) continue;
                if (simulatedUpgradingIds != null && simulatedUpgradingIds.Contains(b.GetInstanceID())) continue;

                int qCount = b.ProductionQueueCount + GetDictValue(simulatedExtraQueued, b.GetInstanceID());
                if (b.MaxProductionQueue > 0 && qCount >= b.MaxProductionQueue) continue;

                var trainable = b.BuildingData?.TrainableUnits;
                if (trainable == null) continue;
                for (int t = 0; t < trainable.Length; t++)
                {
                    if (trainable[t] != null && trainable[t].Type == unitType) return b;
                }
            }
            return null;
        }

        private static BuildingController FindUpgradeableBuilding(
            int playerId,
            BuildingType buildingType,
            HashSet<int> simulatedUpgradingIds)
        {
            var buildings = EntityRegistry.AllBuildings;
            for (int i = 0; i < buildings.Count; i++)
            {
                var b = buildings[i];
                if (b == null || !b.IsAlive || !b.IsConstructed || b.IsUpgrading) continue;
                if (simulatedUpgradingIds != null && simulatedUpgradingIds.Contains(b.GetInstanceID())) continue;
                if (b.BelongsTo(playerId) && b.BuildingType == buildingType && b.UpgradeTarget != null)
                {
                    return b;
                }
            }
            return null;
        }

        private static bool HasAvailableResourceNode(ResourceType resourceType, int playerId, FogOfWarManager fog)
        {
            var allNodes = EntityRegistry.AllResourceNodes;
            for (int i = 0; i < allNodes.Count; i++)
            {
                var n = allNodes[i];
                if (n == null || n.IsDepleted || !n.HasAvailableSlots) continue;
                if (n.ResourceType != resourceType) continue;
                if (!VisibilityService.CanSeeResourceNode(n, playerId, fog)) continue;
                return true;
            }
            return false;
        }

        private static bool HasAvailableFarm(int playerId)
        {
            var buildings = EntityRegistry.AllBuildings;
            for (int i = 0; i < buildings.Count; i++)
            {
                var b = buildings[i];
                if (b == null || !b.IsAlive || !b.BelongsTo(playerId)) continue;
                var farm = b.GetComponent<FarmController>();
                if (farm != null && farm.IsOperational && farm.HasAvailableSlots)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool HasPlacementOverlap(Vector3 checkCenter, Vector3 extents, List<(Vector3 center, Vector3 extents)> simulatedPlacements)
        {
            const float margin = 0.25f;
            var hits = Physics.OverlapBox(checkCenter, extents + Vector3.one * margin, Quaternion.identity, ~0, QueryTriggerInteraction.Collide);
            for (int i = 0; i < hits.Length; i++)
            {
                if (hits[i] == null) continue;
                if (hits[i].GetComponentInParent<BuildingController>() != null ||
                    hits[i].GetComponentInParent<ResourceNode>() != null)
                {
                    return true;
                }
            }

            for (int i = 0; i < simulatedPlacements.Count; i++)
            {
                var p = simulatedPlacements[i];
                if (Mathf.Abs(checkCenter.x - p.center.x) < (extents.x + p.extents.x + margin) &&
                    Mathf.Abs(checkCenter.z - p.center.z) < (extents.z + p.extents.z + margin))
                {
                    return true;
                }
            }

            return false;
        }

        private static Vector3 EstimatePrefabExtents(GameObject prefab)
        {
            var box = prefab.GetComponentInChildren<BoxCollider>();
            if (box != null)
            {
                Vector3 s = box.transform.localScale;
                return new Vector3(
                    Mathf.Abs(box.size.x * s.x) * 0.5f,
                    Mathf.Abs(box.size.y * s.y) * 0.5f,
                    Mathf.Abs(box.size.z * s.z) * 0.5f);
            }
            Vector3 ls = prefab.transform.localScale;
            return new Vector3(Mathf.Abs(ls.x) * 0.5f, Mathf.Abs(ls.y) * 0.5f, Mathf.Abs(ls.z) * 0.5f);
        }

        private static float EstimatePrefabPivotToBottom(GameObject prefab)
        {
            if (prefab == null) return 0f;
            var box = prefab.GetComponentInChildren<BoxCollider>();
            if (box != null)
            {
                Vector3 s = box.transform.localScale;
                float halfY = Mathf.Abs(box.size.y * s.y) * 0.5f;
                float centerY = box.center.y * s.y;
                float childOffsetY = box.transform == prefab.transform
                    ? 0f
                    : box.transform.localPosition.y * prefab.transform.localScale.y;
                return Mathf.Max(0f, halfY - (centerY + childOffsetY));
            }

            var mf = prefab.GetComponentInChildren<MeshFilter>();
            if (mf != null && mf.sharedMesh != null)
            {
                Vector3 s = mf.transform.localScale;
                return Mathf.Max(0f, -(mf.sharedMesh.bounds.min.y * s.y));
            }

            return Mathf.Abs(prefab.transform.localScale.y) * 0.5f;
        }

        private static bool IsFiniteVector(Vector3 v)
        {
            return !float.IsNaN(v.x) && !float.IsInfinity(v.x) &&
                   !float.IsNaN(v.y) && !float.IsInfinity(v.y) &&
                   !float.IsNaN(v.z) && !float.IsInfinity(v.z);
        }

        private static List<UnitController> ResolveUnits(int playerId, List<int> ids)
        {
            var result = new List<UnitController>();
            if (ids == null || ids.Count == 0)
            {
                return result;
            }

            var all = EntityRegistry.AllUnits;
            var idSet = new HashSet<int>(ids);
            for (int i = 0; i < all.Count; i++)
            {
                if (all[i] != null && all[i].IsAlive && all[i].BelongsTo(playerId) && idSet.Contains(all[i].GetInstanceID()))
                {
                    result.Add(all[i]);
                }
            }
            return result;
        }

        private static RtsEntity FindEntityByInstanceId(int instanceId)
        {
            var all = EntityRegistry.AllEntities;
            for (int i = 0; i < all.Count; i++)
            {
                if (all[i] != null && all[i].GetInstanceID() == instanceId) return all[i];
            }
            return null;
        }
    }
}
