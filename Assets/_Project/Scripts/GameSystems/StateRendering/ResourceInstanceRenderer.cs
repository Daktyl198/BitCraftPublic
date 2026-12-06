using System;
using System.Collections.Generic;
using BitCraft.Audio;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace BitCraft.Tools
{
    /// <summary>
    /// GPU-instanced renderer for static world resources flagged with ResourceModels.gpuInstance.
    /// Uses a single cell for sparse prototypes and 128m spatial cells (override via -resourceCellSize=)
    /// for dense prototypes, coalesces identical child meshes per prototype into single
    /// RenderMeshInstanced batches, replicates LODGroup selection (while skipping stripped/dead
    /// AmplifyImpostor LODs), and supports O(1) add/update/swap-remove.
    /// Pass -noResourceInstancing on the command line to disable for A/B comparison.
    /// </summary>
    public static class ResourceInstanceRenderer
    {
        private const int MaxInstancesPerCall = 1023;
        private const float DefaultCellSize = 128f;
        private const int CellSplitThreshold = 128;
        private const int CellMergeThreshold = 64;
        private const float OffScreenShadowCullMargin = 32f;
        private const float DeadImpostorFallbackCullScreenHeight = 0.015f;
        private const float DeadImpostorExtendMinScreenHeight = 0.12f;
        private const string InvisibleFallbackShaderName = "BitCraft/Fallback/Invisible";
        private const string InternalErrorShaderName = "Hidden/InternalErrorShader";

        public struct InstanceHandle
        {
            internal int Generation;
            internal int PrototypeId;
            internal int SlotId;

            public bool IsValid => Generation > 0 && PrototypeId > 0 && SlotId >= 0;
        }

        private struct DrawItemKey : IEquatable<DrawItemKey>
        {
            public Mesh Mesh;
            public int SubMesh;
            public Material Material;
            public ShadowCastingMode ShadowMode;
            public bool ReceiveShadows;
            public int Layer;
            public uint RenderingLayerMask;

            public bool Equals(DrawItemKey other) =>
                ReferenceEquals(Mesh, other.Mesh) &&
                SubMesh == other.SubMesh &&
                ReferenceEquals(Material, other.Material) &&
                ShadowMode == other.ShadowMode &&
                ReceiveShadows == other.ReceiveShadows &&
                Layer == other.Layer &&
                RenderingLayerMask == other.RenderingLayerMask;

            public override bool Equals(object obj) => obj is DrawItemKey other && Equals(other);

            public override int GetHashCode()
            {
                unchecked
                {
                    var h = Mesh != null ? Mesh.GetHashCode() : 0;
                    h = (h * 397) ^ SubMesh;
                    h = (h * 397) ^ (Material != null ? Material.GetHashCode() : 0);
                    h = (h * 397) ^ (int)ShadowMode;
                    h = (h * 397) ^ (ReceiveShadows ? 1 : 0);
                    h = (h * 397) ^ Layer;
                    h = (h * 397) ^ (int)RenderingLayerMask;
                    return h;
                }
            }
        }

        private sealed class DrawItem
        {
            public Mesh Mesh;
            public int SubMesh;
            public RenderParams Params;
            public readonly List<Matrix4x4> LocalMatrices = new();
            public readonly List<Vector3> LocalBoundsCenters = new();
            public readonly List<Vector3> LocalBoundsExtents = new();
            public bool SingleIdentity;
        }

        private sealed class LodBucket
        {
            public float ScreenRelativeHeight;
            public readonly List<DrawItem> Items = new();
            public bool CastsShadows;
        }

        private struct SlotRecord
        {
            public Cell Cell;
            public int IndexInCell;
        }

        private sealed class Cell
        {
            public long Key;
            public readonly List<Matrix4x4> Source = new();
            public readonly List<int> SlotIds = new();
            // [lodIndex][itemIndex] -> packed world matrices (length >= Source.Count * item.LocalMatrices.Count)
            public Matrix4x4[][][] PackedByLod;
            public int PackedInstanceCount;
            public Bounds WorldBounds;
            public bool Dirty;
        }

        private sealed class Prototype
        {
            public int Id;
            public GameObject Prefab;
            public string DebugName;
            public readonly List<LodBucket> Lods = new();
            public float LodWorldSize;
            public bool HasLodGroup;
            public bool CastsShadows;
            public bool UseCells;
            public int ActiveCount;
            public readonly Cell SingleCell = new();
            public readonly Dictionary<long, Cell> Cells = new();
            public readonly List<SlotRecord> Slots = new();
            public readonly Stack<int> FreeSlots = new();
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            public int LastOnScreenCells;
            public int LastOffScreenShadowCells;
            public int LastCulledCells;
            public int LastOnScreenCalls;
            public int LastOffScreenShadowCalls;
            public int LastOnScreenInstances;
            public int LastOffScreenShadowInstances;
#endif
        }

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        internal struct FrameStats
        {
            public int TotalPrototypes;
            public int ActivePrototypes;
            public int TotalInstances;
            public int TotalCells;
            public int OnScreenCells;
            public int OffScreenShadowCells;
            public int CulledCells;
            public int OnScreenDrawCalls;
            public int OffScreenShadowDrawCalls;
            public int OnScreenInstances;
            public int OffScreenShadowInstances;
            public int DirtyCellsPacked;
            public double DrawCpuMs;
        }

        internal struct PrototypeSnapshot
        {
            public string Name;
            public int ActiveInstances;
            public int CellCount;
            public int LodCount;
            public bool CastsShadows;
            public int OnScreenCells;
            public int OffScreenShadowCells;
            public int OnScreenCalls;
            public int OffScreenShadowCalls;
            public int OnScreenInstances;
            public int OffScreenShadowInstances;
            public long EstimatedTrisPerInstance;
        }

        internal static FrameStats LastFrameStats => _lastFrameStats;
        internal static int AccidentalPromotionCount { get; private set; }
        internal static int ExplicitPromotionCount { get; private set; }

        private static FrameStats _lastFrameStats;
        private static FrameStats _currentFrameStats;
        private static int _accidentalPromotionLogCount;
#endif

        private static readonly Dictionary<GameObject, bool> EligibilityCache = new(256);
        private static readonly Dictionary<GameObject, Prototype> PrototypeByPrefab = new(128);
        private static readonly List<Prototype> PrototypesById = new(128) { null }; // 1-based so PrototypeId == 0 is invalid
        private static readonly Stack<Cell> CellPool = new(256);
        private static readonly Dictionary<int, Stack<Matrix4x4[]>> MatrixArrayPool = new();
        private static readonly Plane[] FrustumPlanes = new Plane[6];

        private static Driver _driver;
        private static int _generation = 1;
        private static bool _hasParsedCliArgs;
        private static bool _disabledByCli;
        private static float _cellSize = DefaultCellSize;

        public static float ActiveCellSize
        {
            get
            {
                EnsureCliArgsParsed();
                return _cellSize;
            }
        }

        public static bool IsEnabled
        {
            get
            {
                if (!Application.isPlaying)
                {
                    return false;
                }

                EnsureCliArgsParsed();
                return !_disabledByCli;
            }
        }

        private static void EnsureCliArgsParsed()
        {
            if (_hasParsedCliArgs)
            {
                return;
            }

            _hasParsedCliArgs = true;
            const string cellPrefix = "-resourceCellSize=";
            var args = Environment.GetCommandLineArgs();
            for (var i = 0; i < args.Length; i++)
            {
                var arg = args[i];
                if (string.Equals(arg, "-noResourceInstancing", StringComparison.OrdinalIgnoreCase))
                {
                    _disabledByCli = true;
                }
                else if (arg.StartsWith(cellPrefix, StringComparison.OrdinalIgnoreCase) &&
                         float.TryParse(arg.Substring(cellPrefix.Length), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
                {
                    _cellSize = Mathf.Clamp(parsed, 8f, 256f);
                }
            }
        }

        public static bool IsEligible(GameObject prefab)
        {
            if (!IsEnabled || prefab == null)
            {
                return false;
            }

            if (EligibilityCache.TryGetValue(prefab, out var eligible))
            {
                return eligible;
            }

            eligible = EvaluateEligibility(prefab, out var reason);
            EligibilityCache[prefab] = eligible;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            if (!eligible)
            {
                Debug.Log($"[ResourceInstanceRenderer] Excluding gpuInstance prefab '{prefab.name}': {reason}");
            }
#endif
            return eligible;
        }

        private static bool EvaluateEligibility(GameObject prefab, out string reason)
        {
            if (prefab.GetComponentInChildren<FadeDitherOpaque>(true) != null)
            {
                reason = "has FadeDitherOpaque (deferred to v2)";
                return false;
            }

            if (prefab.GetComponentInChildren<SkinnedMeshRenderer>(true) != null)
            {
                reason = "has SkinnedMeshRenderer";
                return false;
            }

            if (prefab.GetComponentInChildren<Animator>(true) != null)
            {
                reason = "has Animator";
                return false;
            }

            var root = prefab.transform;
            var particleSystems = prefab.GetComponentsInChildren<ParticleSystem>(true);
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            var activeNonAutoParticleSystems = 0;
#endif
            for (var i = 0; i < particleSystems.Length; i++)
            {
                var ps = particleSystems[i];
                if (ps == null)
                {
                    continue;
                }

                var isActive = ps.gameObject.activeSelf && TerrainInstanceRenderer.IsActiveBelowRoot(ps.transform, root);
                if (isActive && ps.main.playOnAwake)
                {
                    reason = "has active playOnAwake ParticleSystem";
                    return false;
                }
#if UNITY_EDITOR || DEVELOPMENT_BUILD
                if (isActive)
                {
                    activeNonAutoParticleSystems++;
                }
#endif
            }

            if (prefab.GetComponentInChildren<PointSourceAudio>(true) != null)
            {
                reason = "has PointSourceAudio";
                return false;
            }

            if (prefab.GetComponentInChildren<PlaceAtWaterLevel>(true) != null)
            {
                reason = "has PlaceAtWaterLevel";
                return false;
            }

            if (prefab.GetComponentInChildren<PrefabRandomizer>(true) != null)
            {
                reason = "has PrefabRandomizer";
                return false;
            }

            if (prefab.GetComponentInChildren<RandomObjectDisabler>(true) != null)
            {
                reason = "has RandomObjectDisabler";
                return false;
            }

            var meshRenderers = prefab.GetComponentsInChildren<MeshRenderer>(true);
            var foundRenderable = false;
            for (var i = 0; i < meshRenderers.Length; i++)
            {
                var r = meshRenderers[i];
                if (r == null || !r.enabled || !TerrainInstanceRenderer.IsActiveBelowRoot(r.transform, root))
                {
                    continue;
                }

                if (!IsDeadStrippedRenderer(r))
                {
                    foundRenderable = true;
                    break;
                }
            }

            if (!foundRenderable)
            {
                reason = "no active renderable MeshRenderer";
                return false;
            }

#if UNITY_EDITOR || DEVELOPMENT_BUILD
            if (particleSystems.Length > 0)
            {
                Debug.Log($"[ResourceInstanceRenderer] Instancing gpuInstance prefab '{prefab.name}' with {particleSystems.Length} non-auto ParticleSystem(s) (activeNonAuto={activeNonAutoParticleSystems})");
            }
#endif
            reason = null;
            return true;
        }

        public static bool IsHandleLive(InstanceHandle handle) =>
            handle.IsValid && handle.Generation == _generation;

        public static InstanceHandle Add(GameObject prefab, Matrix4x4 worldMatrix)
        {
            if (prefab == null)
            {
                return default;
            }

            if (!PrototypeByPrefab.TryGetValue(prefab, out var prototype))
            {
                prototype = BuildPrototype(prefab);
                if (prototype == null)
                {
                    EligibilityCache[prefab] = false;
                    return default;
                }

                PrototypeByPrefab[prefab] = prototype;
                PrototypesById.Add(prototype);
            }

            EnsureDriver();

            Cell targetCell;
            if (prototype.UseCells)
            {
                var key = ComputeCellKey(worldMatrix.m03, worldMatrix.m23);
                if (!prototype.Cells.TryGetValue(key, out targetCell))
                {
                    targetCell = RentCell(key);
                    prototype.Cells.Add(key, targetCell);
                }
            }
            else
            {
                targetCell = prototype.SingleCell;
            }

            int slotId;
            if (prototype.FreeSlots.Count > 0)
            {
                slotId = prototype.FreeSlots.Pop();
            }
            else
            {
                slotId = prototype.Slots.Count;
                prototype.Slots.Add(default);
            }

            var indexInCell = targetCell.Source.Count;
            targetCell.Source.Add(worldMatrix);
            targetCell.SlotIds.Add(slotId);
            targetCell.Dirty = true;

            prototype.Slots[slotId] = new SlotRecord { Cell = targetCell, IndexInCell = indexInCell };
            prototype.ActiveCount++;

            if (!prototype.UseCells && prototype.ActiveCount >= CellSplitThreshold)
            {
                SplitIntoCells(prototype);
            }

            return new InstanceHandle { Generation = _generation, PrototypeId = prototype.Id, SlotId = slotId };
        }

        public static void UpdateTransform(InstanceHandle handle, Matrix4x4 worldMatrix)
        {
            if (!handle.IsValid || handle.Generation != _generation || handle.PrototypeId >= PrototypesById.Count)
            {
                return;
            }

            var prototype = PrototypesById[handle.PrototypeId];
            if (prototype == null || handle.SlotId >= prototype.Slots.Count)
            {
                return;
            }

            var slot = prototype.Slots[handle.SlotId];
            var oldCell = slot.Cell;
            if (oldCell == null || slot.IndexInCell < 0 || slot.IndexInCell >= oldCell.Source.Count)
            {
                return;
            }

            if (!prototype.UseCells)
            {
                oldCell.Source[slot.IndexInCell] = worldMatrix;
                oldCell.Dirty = true;
                return;
            }

            var newKey = ComputeCellKey(worldMatrix.m03, worldMatrix.m23);
            if (newKey == oldCell.Key)
            {
                oldCell.Source[slot.IndexInCell] = worldMatrix;
                oldCell.Dirty = true;
                return;
            }

            // Moved to a different cell (e.g., floating-origin shift)
            RemoveFromCell(prototype, oldCell, slot.IndexInCell);

            if (!prototype.Cells.TryGetValue(newKey, out var newCell))
            {
                newCell = RentCell(newKey);
                prototype.Cells.Add(newKey, newCell);
            }

            var newIndex = newCell.Source.Count;
            newCell.Source.Add(worldMatrix);
            newCell.SlotIds.Add(handle.SlotId);
            newCell.Dirty = true;

            prototype.Slots[handle.SlotId] = new SlotRecord { Cell = newCell, IndexInCell = newIndex };
        }

        public static void Remove(ref InstanceHandle handle)
        {
            if (!handle.IsValid)
            {
                return;
            }

            var gen = handle.Generation;
            var protoId = handle.PrototypeId;
            var slotId = handle.SlotId;
            handle = default;

            if (gen != _generation || protoId >= PrototypesById.Count)
            {
                return;
            }

            var prototype = PrototypesById[protoId];
            if (prototype == null || slotId >= prototype.Slots.Count)
            {
                return;
            }

            var slot = prototype.Slots[slotId];
            if (slot.Cell == null || slot.IndexInCell < 0 || slot.IndexInCell >= slot.Cell.Source.Count)
            {
                return;
            }

            RemoveFromCell(prototype, slot.Cell, slot.IndexInCell);
            prototype.Slots[slotId] = new SlotRecord { Cell = null, IndexInCell = -1 };
            prototype.FreeSlots.Push(slotId);
            prototype.ActiveCount = Mathf.Max(0, prototype.ActiveCount - 1);

            if (prototype.UseCells && prototype.ActiveCount <= CellMergeThreshold)
            {
                MergeIntoSingleCell(prototype);
            }
        }

        private static void SplitIntoCells(Prototype prototype)
        {
            prototype.UseCells = true;
            var src = prototype.SingleCell;
            var count = src.Source.Count;
            for (var i = 0; i < count; i++)
            {
                var m = src.Source[i];
                var slotId = src.SlotIds[i];
                var key = ComputeCellKey(m.m03, m.m23);
                if (!prototype.Cells.TryGetValue(key, out var cell))
                {
                    cell = RentCell(key);
                    prototype.Cells.Add(key, cell);
                }

                var idx = cell.Source.Count;
                cell.Source.Add(m);
                cell.SlotIds.Add(slotId);
                cell.Dirty = true;
                prototype.Slots[slotId] = new SlotRecord { Cell = cell, IndexInCell = idx };
            }

            ResetCellContents(src);
        }

        private static void MergeIntoSingleCell(Prototype prototype)
        {
            prototype.UseCells = false;
            var dst = prototype.SingleCell;
            ResetCellContents(dst);

            foreach (var cell in prototype.Cells.Values)
            {
                var count = cell.Source.Count;
                for (var i = 0; i < count; i++)
                {
                    var slotId = cell.SlotIds[i];
                    var idx = dst.Source.Count;
                    dst.Source.Add(cell.Source[i]);
                    dst.SlotIds.Add(slotId);
                    prototype.Slots[slotId] = new SlotRecord { Cell = dst, IndexInCell = idx };
                }

                ReturnCell(cell);
            }

            prototype.Cells.Clear();
            dst.Dirty = dst.Source.Count > 0;
        }

        public static void ClearAll()
        {
            _generation++;
            if (_generation <= 0)
            {
                _generation = 1;
            }

            for (var i = 1; i < PrototypesById.Count; i++)
            {
                var p = PrototypesById[i];
                if (p == null)
                {
                    continue;
                }

                ResetCellContents(p.SingleCell);
                foreach (var cell in p.Cells.Values)
                {
                    ReturnCell(cell);
                }

                p.Cells.Clear();
                p.Slots.Clear();
                p.FreeSlots.Clear();
                p.ActiveCount = 0;
                p.UseCells = false;
            }

            PrototypeByPrefab.Clear();
            PrototypesById.Clear();
            PrototypesById.Add(null);
            EligibilityCache.Clear();

#if UNITY_EDITOR || DEVELOPMENT_BUILD
            _lastFrameStats = default;
            _currentFrameStats = default;
            AccidentalPromotionCount = 0;
            ExplicitPromotionCount = 0;
            _accidentalPromotionLogCount = 0;
#endif
        }

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        internal static void RecordExplicitPromotion()
        {
            ExplicitPromotionCount++;
        }

        internal static void RecordAccidentalPromotion(string prefabName)
        {
            AccidentalPromotionCount++;
            if (_accidentalPromotionLogCount < 20)
            {
                _accidentalPromotionLogCount++;
                Debug.LogWarning(
                    $"[ResourceInstanceRenderer] Implicit promotion via Model/FeatureEntity getter on '{prefabName}' (total={AccidentalPromotionCount}). " +
                    "Use Feature.EnsureModel() for intentional promotion or guard with Feature.HasModelInstance.\n" +
                    Environment.StackTrace);
            }
        }

        internal static void CollectPrototypeSnapshots(List<PrototypeSnapshot> output)
        {
            output.Clear();
            for (var i = 1; i < PrototypesById.Count; i++)
            {
                var p = PrototypesById[i];
                if (p == null || p.ActiveCount == 0 || p.Lods.Count == 0)
                {
                    continue;
                }

                long trisPerInstance = 0;
                var lod0 = p.Lods[0];
                for (var j = 0; j < lod0.Items.Count; j++)
                {
                    var item = lod0.Items[j];
                    if (item.Mesh != null && item.SubMesh < item.Mesh.subMeshCount)
                    {
                        trisPerInstance += (item.Mesh.GetIndexCount(item.SubMesh) / 3) * item.LocalMatrices.Count;
                    }
                }

                output.Add(new PrototypeSnapshot
                {
                    Name = p.DebugName ?? "<null>",
                    ActiveInstances = p.ActiveCount,
                    CellCount = p.UseCells ? p.Cells.Count : 1,
                    LodCount = p.Lods.Count,
                    CastsShadows = p.CastsShadows,
                    OnScreenCells = p.LastOnScreenCells,
                    OffScreenShadowCells = p.LastOffScreenShadowCells,
                    OnScreenCalls = p.LastOnScreenCalls,
                    OffScreenShadowCalls = p.LastOffScreenShadowCalls,
                    OnScreenInstances = p.LastOnScreenInstances,
                    OffScreenShadowInstances = p.LastOffScreenShadowInstances,
                    EstimatedTrisPerInstance = trisPerInstance,
                });
            }
        }
#endif

        private static Prototype BuildPrototype(GameObject prefab)
        {
            var root = prefab.transform;
            // CreateModelInstance resets _model.transform.localPosition = Vector3.zero while keeping localRotation and localScale.
            var prefabRootMatrix = Matrix4x4.TRS(Vector3.zero, root.localRotation, root.localScale);
            var rootWorldToLocal = root.worldToLocalMatrix;

            var prototype = new Prototype
            {
                Id = PrototypesById.Count,
                Prefab = prefab,
                DebugName = prefab.name,
            };

            var lodGroups = prefab.GetComponentsInChildren<LODGroup>(true);
            if (lodGroups.Length == 1 && lodGroups[0] != null && lodGroups[0].lodCount > 0)
            {
                var lg = lodGroups[0];
                var lods = lg.GetLODs();
                var validCount = lods.Length;
                while (validCount > 1 && IsDeadStrippedLod(lods[validCount - 1]))
                {
                    validCount--;
                }

                var strippedTrailing = validCount < lods.Length;
                var lgScale = lg.transform.lossyScale;
                var maxScale = Mathf.Max(Mathf.Abs(lgScale.x), Mathf.Max(Mathf.Abs(lgScale.y), Mathf.Abs(lgScale.z)));
                prototype.HasLodGroup = true;
                prototype.LodWorldSize = Mathf.Max(0.1f, lg.size * maxScale);

                for (var l = 0; l < validCount; l++)
                {
                    var cutoff = lods[l].screenRelativeTransitionHeight;
                    if (strippedTrailing && l == validCount - 1 && cutoff >= DeadImpostorExtendMinScreenHeight)
                    {
                        cutoff = DeadImpostorFallbackCullScreenHeight;
                    }

                    var bucket = BuildLodBucket(lods[l].renderers, root, prefabRootMatrix, rootWorldToLocal, cutoff);
                    if (bucket != null)
                    {
                        prototype.Lods.Add(bucket);
                        if (bucket.CastsShadows)
                        {
                            prototype.CastsShadows = true;
                        }
                    }
                }
            }
            else
            {
                // No LODGroup or multiple child LODGroups: gather LOD 0 from each LODGroup plus any non-LODGroup MeshRenderers.
                var collected = new List<Renderer>(16);
                var seenInLodGroups = new HashSet<Renderer>();
                float minCutoff = 0f;
                float maxLodWorldSize = 0f;

                for (var g = 0; g < lodGroups.Length; g++)
                {
                    var lg = lodGroups[g];
                    if (lg == null || lg.lodCount == 0)
                    {
                        continue;
                    }

                    var lods = lg.GetLODs();
                    for (var l = 0; l < lods.Length; l++)
                    {
                        var rs = lods[l].renderers;
                        if (rs == null) continue;
                        for (var r = 0; r < rs.Length; r++)
                        {
                            if (rs[r] != null)
                            {
                                seenInLodGroups.Add(rs[r]);
                            }
                        }
                    }

                    var lod0 = lods[0].renderers;
                    if (lod0 != null)
                    {
                        for (var r = 0; r < lod0.Length; r++)
                        {
                            if (lod0[r] != null)
                            {
                                collected.Add(lod0[r]);
                            }
                        }
                    }

                    var validCount = lods.Length;
                    while (validCount > 1 && IsDeadStrippedLod(lods[validCount - 1]))
                    {
                        validCount--;
                    }

                    var cutoff = lods[validCount - 1].screenRelativeTransitionHeight;
                    if (validCount < lods.Length && cutoff >= DeadImpostorExtendMinScreenHeight)
                    {
                        cutoff = DeadImpostorFallbackCullScreenHeight;
                    }

                    var lgScale = lg.transform.lossyScale;
                    var maxScale = Mathf.Max(Mathf.Abs(lgScale.x), Mathf.Max(Mathf.Abs(lgScale.y), Mathf.Abs(lgScale.z)));
                    maxLodWorldSize = Mathf.Max(maxLodWorldSize, lg.size * maxScale);
                    if (cutoff > 0f && (minCutoff <= 0f || cutoff < minCutoff))
                    {
                        minCutoff = cutoff;
                    }
                }

                var allMeshRenderers = prefab.GetComponentsInChildren<MeshRenderer>(true);
                for (var i = 0; i < allMeshRenderers.Length; i++)
                {
                    var mr = allMeshRenderers[i];
                    if (mr != null && !seenInLodGroups.Contains(mr))
                    {
                        collected.Add(mr);
                    }
                }

                if (lodGroups.Length > 0 && minCutoff > 0f && maxLodWorldSize > 0.1f)
                {
                    prototype.HasLodGroup = true;
                    prototype.LodWorldSize = maxLodWorldSize;
                }

                var bucket = BuildLodBucket(collected, root, prefabRootMatrix, rootWorldToLocal, minCutoff);
                if (bucket != null)
                {
                    prototype.Lods.Add(bucket);
                    prototype.CastsShadows = bucket.CastsShadows;
                }
            }

            if (prototype.Lods.Count == 0)
            {
                return null;
            }

            return prototype;
        }

        private static LodBucket BuildLodBucket(
            IEnumerable<Renderer> renderers,
            Transform root,
            Matrix4x4 prefabRootMatrix,
            Matrix4x4 rootWorldToLocal,
            float screenRelativeHeight)
        {
            if (renderers == null)
            {
                return null;
            }

            var bucket = new LodBucket { ScreenRelativeHeight = screenRelativeHeight };
            var itemMap = new Dictionary<DrawItemKey, DrawItem>(8);

            foreach (var renderer in renderers)
            {
                if (renderer == null || !renderer.enabled || !TerrainInstanceRenderer.IsActiveBelowRoot(renderer.transform, root))
                {
                    continue;
                }

                if (!(renderer is MeshRenderer))
                {
                    continue;
                }

                var filter = renderer.GetComponent<MeshFilter>();
                var mesh = filter != null ? filter.sharedMesh : null;
                if (mesh == null)
                {
                    continue;
                }

                var local = prefabRootMatrix * rootWorldToLocal * renderer.transform.localToWorldMatrix;
                var meshBounds = mesh.bounds;
                var materials = renderer.sharedMaterials;
                var subCount = Mathf.Min(mesh.subMeshCount, materials.Length);
                var castMode = renderer.shadowCastingMode;
                var receiveShadows = renderer.receiveShadows;
                var layer = renderer.gameObject.layer;
                var renderingLayerMask = renderer.renderingLayerMask;

                for (var subMesh = 0; subMesh < subCount; subMesh++)
                {
                    var rawMat = materials[subMesh];
                    if (rawMat == null || rawMat.shader == null ||
                        rawMat.shader.name == InvisibleFallbackShaderName ||
                        rawMat.shader.name == InternalErrorShaderName)
                    {
                        continue;
                    }

                    var material = TerrainInstanceRenderer.GetInstancedMaterial(rawMat);
                    if (material == null)
                    {
                        continue;
                    }

                    if (castMode != ShadowCastingMode.Off)
                    {
                        bucket.CastsShadows = true;
                    }

                    var key = new DrawItemKey
                    {
                        Mesh = mesh,
                        SubMesh = subMesh,
                        Material = material,
                        ShadowMode = castMode,
                        ReceiveShadows = receiveShadows,
                        Layer = layer,
                        RenderingLayerMask = renderingLayerMask,
                    };

                    if (!itemMap.TryGetValue(key, out var item))
                    {
                        item = new DrawItem
                        {
                            Mesh = mesh,
                            SubMesh = subMesh,
                            Params = new RenderParams(material)
                            {
                                shadowCastingMode = castMode,
                                receiveShadows = receiveShadows,
                                layer = layer,
                                renderingLayerMask = renderingLayerMask,
                            },
                        };
                        itemMap.Add(key, item);
                        bucket.Items.Add(item);
                    }

                    item.LocalMatrices.Add(local);
                    item.LocalBoundsCenters.Add(meshBounds.center);
                    item.LocalBoundsExtents.Add(meshBounds.extents);
                }
            }

            if (bucket.Items.Count == 0)
            {
                return null;
            }

            for (var i = 0; i < bucket.Items.Count; i++)
            {
                var item = bucket.Items[i];
                item.SingleIdentity = item.LocalMatrices.Count == 1 && item.LocalMatrices[0].isIdentity;
            }

            return bucket;
        }

        private static bool IsDeadStrippedLod(in LOD lod)
        {
            var renderers = lod.renderers;
            if (renderers == null || renderers.Length == 0)
            {
                return false;
            }

            for (var i = 0; i < renderers.Length; i++)
            {
                if (!IsDeadStrippedRenderer(renderers[i]))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool IsDeadStrippedRenderer(Renderer r)
        {
            if (r == null)
            {
                return true;
            }

            if (r is MeshRenderer)
            {
                if (!r.TryGetComponent<MeshFilter>(out var filter) || filter.sharedMesh == null)
                {
                    return true;
                }
            }

            var mats = r.sharedMaterials;
            if (mats == null || mats.Length == 0)
            {
                return true;
            }

            for (var i = 0; i < mats.Length; i++)
            {
                var mat = mats[i];
                if (mat != null && mat.shader != null &&
                    mat.shader.name != InvisibleFallbackShaderName &&
                    mat.shader.name != InternalErrorShaderName)
                {
                    return false;
                }
            }

            return true;
        }

        private static void RemoveFromCell(Prototype prototype, Cell cell, int indexInCell)
        {
            var last = cell.Source.Count - 1;
            if (indexInCell < last)
            {
                cell.Source[indexInCell] = cell.Source[last];
                var movedSlotId = cell.SlotIds[last];
                cell.SlotIds[indexInCell] = movedSlotId;
                prototype.Slots[movedSlotId] = new SlotRecord { Cell = cell, IndexInCell = indexInCell };
            }

            cell.Source.RemoveAt(last);
            cell.SlotIds.RemoveAt(last);
            cell.Dirty = true;

            if (cell.Source.Count == 0 && prototype.UseCells && cell != prototype.SingleCell)
            {
                prototype.Cells.Remove(cell.Key);
                ReturnCell(cell);
            }
        }

        private static void PackDirtyCell(Cell cell, Prototype prototype)
        {
            cell.Dirty = false;
            var count = cell.Source.Count;
            cell.PackedInstanceCount = count;
            if (count == 0)
            {
                cell.WorldBounds = default;
                return;
            }

            var lodCount = prototype.Lods.Count;
            if (cell.PackedByLod == null || cell.PackedByLod.Length != lodCount)
            {
                ReturnPackedArrays(cell);
                cell.PackedByLod = new Matrix4x4[lodCount][][];
            }

            var min = new Vector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
            var max = new Vector3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);

            for (var lodIdx = 0; lodIdx < lodCount; lodIdx++)
            {
                var lod = prototype.Lods[lodIdx];
                var itemCount = lod.Items.Count;
                if (cell.PackedByLod[lodIdx] == null || cell.PackedByLod[lodIdx].Length != itemCount)
                {
                    cell.PackedByLod[lodIdx] = new Matrix4x4[itemCount][];
                }

                var expandBounds = lodIdx == 0;
                for (var itemIdx = 0; itemIdx < itemCount; itemIdx++)
                {
                    var item = lod.Items[itemIdx];
                    var subCount = item.LocalMatrices.Count;
                    var totalMatrices = count * subCount;
                    var arr = EnsurePooledMatrixArray(ref cell.PackedByLod[lodIdx][itemIdx], totalMatrices);

                    if (item.SingleIdentity)
                    {
                        var c = item.LocalBoundsCenters[0];
                        var e = item.LocalBoundsExtents[0];
                        for (var k = 0; k < count; k++)
                        {
                            var m = cell.Source[k];
                            arr[k] = m;
                            if (expandBounds)
                            {
                                ExpandWorldBounds(m, c, e, ref min, ref max);
                            }
                        }
                    }
                    else
                    {
                        var outIdx = 0;
                        for (var k = 0; k < count; k++)
                        {
                            var baseMat = cell.Source[k];
                            for (var s = 0; s < subCount; s++)
                            {
                                var m = baseMat * item.LocalMatrices[s];
                                arr[outIdx++] = m;
                                if (expandBounds)
                                {
                                    ExpandWorldBounds(m, item.LocalBoundsCenters[s], item.LocalBoundsExtents[s], ref min, ref max);
                                }
                            }
                        }
                    }
                }
            }

            cell.WorldBounds = new Bounds((min + max) * 0.5f, max - min);
        }

        private static void ExpandWorldBounds(
            in Matrix4x4 m,
            in Vector3 c,
            in Vector3 e,
            ref Vector3 min,
            ref Vector3 max)
        {
            var center = m.MultiplyPoint3x4(c);
            var ex = Mathf.Abs(m.m00) * e.x + Mathf.Abs(m.m01) * e.y + Mathf.Abs(m.m02) * e.z;
            var ey = Mathf.Abs(m.m10) * e.x + Mathf.Abs(m.m11) * e.y + Mathf.Abs(m.m12) * e.z;
            var ez = Mathf.Abs(m.m20) * e.x + Mathf.Abs(m.m21) * e.y + Mathf.Abs(m.m22) * e.z;

            var loX = center.x - ex;
            var loY = center.y - ey;
            var loZ = center.z - ez;
            var hiX = center.x + ex;
            var hiY = center.y + ey;
            var hiZ = center.z + ez;

            if (loX < min.x) min.x = loX;
            if (loY < min.y) min.y = loY;
            if (loZ < min.z) min.z = loZ;
            if (hiX > max.x) max.x = hiX;
            if (hiY > max.y) max.y = hiY;
            if (hiZ > max.z) max.z = hiZ;
        }

        private static void Draw()
        {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            var startTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            _currentFrameStats = default;
            _currentFrameStats.TotalPrototypes = PrototypesById.Count - 1;
#endif
            var cam = GetMainCamera();
            var hasCamera = cam != null;
            var camPos = Vector3.zero;
            var maxShadowCullDistSq = float.PositiveInfinity;
            var lodScale = 1f;

            if (hasCamera)
            {
                camPos = cam.transform.position;
                GeometryUtility.CalculateFrustumPlanes(cam, FrustumPlanes);

                var shadowDistance = GetActiveShadowDistance();
                if (shadowDistance <= 0f)
                {
                    maxShadowCullDistSq = 0f;
                }
                else
                {
                    var maxDist = shadowDistance + OffScreenShadowCullMargin;
                    maxShadowCullDistSq = maxDist * maxDist;
                }

                var halfFovRad = cam.fieldOfView * 0.5f * Mathf.Deg2Rad;
                var tanHalfFov = Mathf.Max(0.001f, Mathf.Tan(halfFovRad));
                lodScale = QualitySettings.lodBias / (2f * tanHalfFov);
            }

            for (var pIdx = 1; pIdx < PrototypesById.Count; pIdx++)
            {
                var prototype = PrototypesById[pIdx];
                if (prototype == null)
                {
                    continue;
                }

#if UNITY_EDITOR || DEVELOPMENT_BUILD
                prototype.LastOnScreenCells = 0;
                prototype.LastOffScreenShadowCells = 0;
                prototype.LastCulledCells = 0;
                prototype.LastOnScreenCalls = 0;
                prototype.LastOffScreenShadowCalls = 0;
                prototype.LastOnScreenInstances = 0;
                prototype.LastOffScreenShadowInstances = 0;
#endif
                if (prototype.ActiveCount == 0 || prototype.Lods.Count == 0)
                {
                    continue;
                }

#if UNITY_EDITOR || DEVELOPMENT_BUILD
                _currentFrameStats.ActivePrototypes++;
                _currentFrameStats.TotalInstances += prototype.ActiveCount;
                _currentFrameStats.TotalCells += prototype.UseCells ? prototype.Cells.Count : 1;
#endif
                if (prototype.UseCells)
                {
                    foreach (var cell in prototype.Cells.Values)
                    {
                        DrawCell(cell, prototype, hasCamera, camPos, maxShadowCullDistSq, lodScale);
                    }
                }
                else
                {
                    DrawCell(prototype.SingleCell, prototype, hasCamera, camPos, maxShadowCullDistSq, lodScale);
                }
            }

#if UNITY_EDITOR || DEVELOPMENT_BUILD
            var elapsedTicks = System.Diagnostics.Stopwatch.GetTimestamp() - startTicks;
            _currentFrameStats.DrawCpuMs = elapsedTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            _lastFrameStats = _currentFrameStats;
#endif
        }

        private static void DrawCell(
            Cell cell,
            Prototype prototype,
            bool hasCamera,
            Vector3 camPos,
            float maxShadowCullDistSq,
            float lodScale)
        {
            if (cell.Dirty)
            {
                PackDirtyCell(cell, prototype);
#if UNITY_EDITOR || DEVELOPMENT_BUILD
                _currentFrameStats.DirtyCellsPacked++;
#endif
            }

            var packedCount = cell.PackedInstanceCount;
            if (packedCount == 0)
            {
                return;
            }

            var onScreen = !hasCamera || GeometryUtility.TestPlanesAABB(FrustumPlanes, cell.WorldBounds);
            var sqrDist = hasCamera ? cell.WorldBounds.SqrDistance(camPos) : 0f;

            if (!onScreen)
            {
                if (!prototype.CastsShadows || (hasCamera && (maxShadowCullDistSq <= 0f || sqrDist > maxShadowCullDistSq)))
                {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
                    _currentFrameStats.CulledCells++;
                    prototype.LastCulledCells++;
#endif
                    return;
                }
            }

            var lodIdx = 0;
            if (hasCamera && prototype.HasLodGroup)
            {
                var lods = prototype.Lods;
                var minDist = Mathf.Sqrt(sqrDist);
                var relativeHeight = minDist > 0.001f ? (prototype.LodWorldSize * lodScale) / minDist : 10f;

                // Apply the last-LOD cull floor to both on-screen and off-screen shadow cells so small objects
                // (flowers, saplings) do not cast shadows far beyond their visibility cutoff.
                if (relativeHeight < lods[lods.Count - 1].ScreenRelativeHeight)
                {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
                    _currentFrameStats.CulledCells++;
                    prototype.LastCulledCells++;
#endif
                    return;
                }

                if (!onScreen)
                {
                    lodIdx = lods.Count - 1;
                }
                else
                {
                    lodIdx = lods.Count - 1;
                    for (var i = 0; i < lods.Count; i++)
                    {
                        if (relativeHeight >= lods[i].ScreenRelativeHeight)
                        {
                            lodIdx = i;
                            break;
                        }
                    }
                }
            }

#if UNITY_EDITOR || DEVELOPMENT_BUILD
            if (onScreen)
            {
                _currentFrameStats.OnScreenCells++;
                prototype.LastOnScreenCells++;
            }
            else
            {
                _currentFrameStats.OffScreenShadowCells++;
                prototype.LastOffScreenShadowCells++;
            }
#endif

            var lod = prototype.Lods[lodIdx];
            var items = lod.Items;
            var packedLod = cell.PackedByLod[lodIdx];
            var itemCount = items.Count;

            for (var i = 0; i < itemCount; i++)
            {
                var item = items[i];
                var rp = item.Params;
                rp.worldBounds = cell.WorldBounds;

                if (!onScreen)
                {
                    if (rp.shadowCastingMode == ShadowCastingMode.Off)
                    {
                        continue;
                    }

                    rp.shadowCastingMode = ShadowCastingMode.ShadowsOnly;
                }

                var matrices = packedLod[i];
                var totalMatrices = packedCount * item.LocalMatrices.Count;
                for (var start = 0; start < totalMatrices; start += MaxInstancesPerCall)
                {
                    var count = Mathf.Min(MaxInstancesPerCall, totalMatrices - start);
                    Graphics.RenderMeshInstanced(rp, item.Mesh, item.SubMesh, matrices, count, start);
#if UNITY_EDITOR || DEVELOPMENT_BUILD
                    if (onScreen)
                    {
                        _currentFrameStats.OnScreenDrawCalls++;
                        _currentFrameStats.OnScreenInstances += count;
                        prototype.LastOnScreenCalls++;
                        prototype.LastOnScreenInstances += count;
                    }
                    else
                    {
                        _currentFrameStats.OffScreenShadowDrawCalls++;
                        _currentFrameStats.OffScreenShadowInstances += count;
                        prototype.LastOffScreenShadowCalls++;
                        prototype.LastOffScreenShadowInstances += count;
                    }
#endif
                }
            }
        }

        private static long ComputeCellKey(float x, float z)
        {
            var size = ActiveCellSize;
            var cx = Mathf.FloorToInt(x / size);
            var cz = Mathf.FloorToInt(z / size);
            return ((long)cx << 32) | (uint)cz;
        }

        private static Cell RentCell(long key)
        {
            var cell = CellPool.Count > 0 ? CellPool.Pop() : new Cell();
            cell.Key = key;
            return cell;
        }

        private static void ReturnCell(Cell cell)
        {
            ResetCellContents(cell);
            CellPool.Push(cell);
        }

        private static void ResetCellContents(Cell cell)
        {
            cell.Source.Clear();
            cell.SlotIds.Clear();
            ReturnPackedArrays(cell);
            cell.PackedInstanceCount = 0;
            cell.WorldBounds = default;
            cell.Dirty = false;
        }

        private static void ReturnPackedArrays(Cell cell)
        {
            if (cell.PackedByLod == null)
            {
                return;
            }

            for (var l = 0; l < cell.PackedByLod.Length; l++)
            {
                var items = cell.PackedByLod[l];
                if (items == null) continue;
                for (var i = 0; i < items.Length; i++)
                {
                    if (items[i] != null)
                    {
                        ReturnMatrixArray(items[i]);
                        items[i] = null;
                    }
                }
            }

            cell.PackedByLod = null;
        }

        private static Matrix4x4[] EnsurePooledMatrixArray(ref Matrix4x4[] current, int minCount)
        {
            if (current != null && current.Length >= minCount)
            {
                return current;
            }

            if (current != null)
            {
                ReturnMatrixArray(current);
            }

            var cap = NextPowerOfTwo(minCount);
            if (MatrixArrayPool.TryGetValue(cap, out var stack) && stack.Count > 0)
            {
                current = stack.Pop();
            }
            else
            {
                current = new Matrix4x4[cap];
            }

            return current;
        }

        private static void ReturnMatrixArray(Matrix4x4[] array)
        {
            if (!MatrixArrayPool.TryGetValue(array.Length, out var stack))
            {
                stack = new Stack<Matrix4x4[]>(16);
                MatrixArrayPool.Add(array.Length, stack);
            }

            if (stack.Count < 64)
            {
                stack.Push(array);
            }
        }

        private static int NextPowerOfTwo(int value)
        {
            var v = Mathf.Max(16, value);
            v--;
            v |= v >> 1;
            v |= v >> 2;
            v |= v >> 4;
            v |= v >> 8;
            v |= v >> 16;
            return v + 1;
        }

        private static float GetActiveShadowDistance()
        {
            var urp = QualitySettings.renderPipeline as UniversalRenderPipelineAsset ??
                      GraphicsSettings.currentRenderPipeline as UniversalRenderPipelineAsset;
            return urp != null ? urp.shadowDistance : QualitySettings.shadowDistance;
        }

        private static Camera GetMainCamera()
        {
            var controller = CameraController.Instance;
            if (controller != null && controller.Camera != null)
            {
                return controller.Camera;
            }

            return Camera.main;
        }

        private static void EnsureDriver()
        {
            if (_driver != null || !Application.isPlaying)
            {
                return;
            }

            var go = new GameObject(nameof(ResourceInstanceRenderer));
            UnityEngine.Object.DontDestroyOnLoad(go);
            _driver = go.AddComponent<Driver>();
        }

        private sealed class Driver : MonoBehaviour
        {
            private void LateUpdate() => Draw();

            private void OnApplicationQuit()
            {
                ClearAll();
            }

            private void OnDestroy()
            {
                if (_driver == this)
                {
                    _driver = null;
                }
            }
        }
    }
}
