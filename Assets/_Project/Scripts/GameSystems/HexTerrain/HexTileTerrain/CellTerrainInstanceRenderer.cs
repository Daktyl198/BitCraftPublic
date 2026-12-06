using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
using Object = UnityEngine.Object;

namespace BitCraft.Tools
{
    /// <summary>
    /// Stage 2 terrain instance renderer: compacts out empty matrix slots, buckets dense prototypes
    /// into spatial world cells with tight per-cell bounds for camera and shadow-cascade culling,
    /// performs CPU frustum culling on non-shadow-casting cells and ShadowsOnly submission on off-screen
    /// casters, and applies exact-hash distance thinning.
    /// </summary>
    public sealed class CellTerrainInstanceRenderer : TerrainInstanceRenderer
    {
        private const int MaxInstancesPerCall = 1023;
        private const float DefaultCellSize = 64f;
        private const int CellSplitThreshold = 128;
        private const int CellMergeThreshold = 64;
        private const float OffScreenShadowCullMargin = 32f;

        private static bool _hasParsedCellSizeArg;
        private static float _cellSize = DefaultCellSize;

        private static float ActiveCellSize
        {
            get
            {
                if (!_hasParsedCellSizeArg)
                {
                    _hasParsedCellSizeArg = true;
                    const string prefix = "-terrainCellSize=";
                    var args = Environment.GetCommandLineArgs();
                    for (var i = 0; i < args.Length; i++)
                    {
                        if (args[i].StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                            float.TryParse(args[i].Substring(prefix.Length), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
                        {
                            _cellSize = Mathf.Clamp(parsed, 16f, 256f);
                            break;
                        }
                    }
                }

                return _cellSize;
            }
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

        private struct SlotRef
        {
            public Cell Cell;
            public int IndexInCell;
        }

        private sealed class Cell
        {
            public long Key;
            public readonly List<Matrix4x4> Source = new();
            public readonly List<int> Slots = new();
            public readonly List<float> Hash = new();
            public int[] SortedOrder;
            public float[] SortedHash;
            public Matrix4x4[][] Combined;
            public int PackedCount;
            public bool IsSortedByHash;
            public Bounds WorldBounds;
            public bool Dirty;
        }

        private sealed class Prototype
        {
            public readonly List<DrawItem> Items = new();
            public Vector4 DensityParams;
            public float FarFraction = 1f;
            public bool CastsShadows;
            public bool UseCells;
            public int ActiveCount;
            public int UsedLength = int.MaxValue;
            public int TrackedSlotLimit;
            public bool ShiftedSinceLastUpdate;
            public readonly Cell SingleCell = new();
            public readonly Dictionary<long, Cell> Cells = new();
            public SlotRef[] SlotToCell = Array.Empty<SlotRef>();
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            public string DebugName;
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
            public int SubMeshItems;
            public int ActiveInstances;
            public int CellCount;
            public bool CastsShadows;
            public int OnScreenCells;
            public int OffScreenShadowCells;
            public int OnScreenCalls;
            public int OffScreenShadowCalls;
            public int OnScreenInstances;
            public int OffScreenShadowInstances;
            public long EstimatedTrisPerInstance;
        }

        internal static CellTerrainInstanceRenderer ActiveInstance { get; private set; }
        internal FrameStats LastFrameStats => _lastFrameStats;
        private FrameStats _lastFrameStats;
        private FrameStats _currentFrameStats;
#endif

        private sealed class HashIndexComparer : IComparer<int>
        {
            public List<float> Hashes;

            public int Compare(int a, int b) => Hashes[a].CompareTo(Hashes[b]);
        }

        private readonly Dictionary<GameObject, Prototype> _prototypes = new();
        private readonly Dictionary<GameObject, int> _pendingUsedLength = new();
        private readonly Dictionary<GameObject, (Vector4 Parameters, float FarFraction)> _pendingDensity = new();
        private readonly Stack<Cell> _cellPool = new();
        private readonly Dictionary<int, Stack<Matrix4x4[]>> _matrixArrayPool = new();
        private readonly List<long> _emptyCellKeys = new();
        private readonly Plane[] _frustumPlanes = new Plane[6];
        private readonly HashIndexComparer _hashComparer = new();

        private Driver _driver;

        public override bool IsValidPrototype(GameObject prefab) =>
            prefab != null && prefab.GetComponentInChildren<MeshFilter>(true) != null;

        public override GameObject ClonePrototype(GameObject original) => Object.Instantiate(original);

        public override void SetUsedLength(GameObject prefab, int usedLength)
        {
            if (prefab == null)
            {
                return;
            }

            if (_prototypes.TryGetValue(prefab, out var prototype))
            {
                prototype.UsedLength = usedLength;
            }
            else
            {
                _pendingUsedLength[prefab] = usedLength;
            }
        }

        public override void SetDistanceDensity(GameObject prefab, Vector4 parameters, float farFraction)
        {
            if (prefab == null)
            {
                return;
            }

            if (_prototypes.TryGetValue(prefab, out var prototype))
            {
                var gridChanged = prototype.DensityParams.x != parameters.x || prototype.DensityParams.y != parameters.y;
                var thinningToggled = (prototype.FarFraction < 1f) != (farFraction < 1f);
                prototype.DensityParams = parameters;
                prototype.FarFraction = farFraction;

                if (gridChanged)
                {
                    RecomputePrototypeHashes(prototype);
                }
                else if (thinningToggled)
                {
                    MarkAllCellsDirty(prototype);
                }
            }
            else
            {
                _pendingDensity[prefab] = (parameters, farFraction);
            }
        }

        public override void Initialize(GameObject prefab, Matrix4x4[] matrices)
        {
            if (prefab == null)
            {
                return;
            }

            if (!_prototypes.TryGetValue(prefab, out var prototype))
            {
                prototype = BuildPrototype(prefab);
                if (_pendingUsedLength.Remove(prefab, out var usedLength))
                {
                    prototype.UsedLength = usedLength;
                }

                if (_pendingDensity.Remove(prefab, out var density))
                {
                    prototype.DensityParams = density.Parameters;
                    prototype.FarFraction = density.FarFraction;
                }

                _prototypes.Add(prefab, prototype);
            }

            RebuildPrototype(prototype, matrices);
            EnsureDriver();
        }

        public override void UpdateMatrices(GameObject prefab, Matrix4x4[] matrices)
        {
            if (prefab == null || matrices == null)
            {
                return;
            }

            if (!_prototypes.TryGetValue(prefab, out var prototype) || prototype.SlotToCell.Length != matrices.Length)
            {
                Initialize(prefab, matrices);
                return;
            }

            var limit = Mathf.Min(Mathf.Max(prototype.UsedLength, prototype.TrackedSlotLimit), matrices.Length);
            ApplySlotRange(prototype, matrices, 0, limit);
            prototype.TrackedSlotLimit = Mathf.Min(prototype.UsedLength, matrices.Length);
            RebalanceCellMode(prototype);
            CheckShiftFastPath(prototype);
            EnsureDriver();
        }

        public override void UpdateMatrices(GameObject prefab, Matrix4x4[] matrices, int start, int count)
        {
            if (prefab == null || matrices == null)
            {
                return;
            }

            if (!_prototypes.TryGetValue(prefab, out var prototype) || prototype.SlotToCell.Length != matrices.Length)
            {
                Initialize(prefab, matrices);
                return;
            }

            if (count <= 0)
            {
                return;
            }

            var end = Mathf.Min(start + count, matrices.Length);
            ApplySlotRange(prototype, matrices, start, end);
            if (end > prototype.TrackedSlotLimit)
            {
                prototype.TrackedSlotLimit = end;
            }

            RebalanceCellMode(prototype);
            EnsureDriver();
        }

        public override void AddFloatingOriginOffset(Vector3 offset)
        {
            var dx = offset.x;
            var dz = offset.z;
            if (dx == 0f && dz == 0f)
            {
                return;
            }

            foreach (var prototype in _prototypes.Values)
            {
                if (prototype.ActiveCount == 0)
                {
                    continue;
                }

                if (prototype.UseCells)
                {
                    foreach (var cell in prototype.Cells.Values)
                    {
                        TranslateCell(cell, prototype.Items, dx, dz);
                    }
                }
                else
                {
                    TranslateCell(prototype.SingleCell, prototype.Items, dx, dz);
                }

                prototype.ShiftedSinceLastUpdate = true;
            }
        }

        public override void Release(GameObject prefab)
        {
            if (prefab == null)
            {
                return;
            }

            if (_prototypes.Remove(prefab, out var prototype))
            {
                ClearPrototypeCells(prototype);
            }

            _pendingUsedLength.Remove(prefab);
            _pendingDensity.Remove(prefab);
        }

        private static Prototype BuildPrototype(GameObject prefab)
        {
            var prototype = new Prototype();
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            prototype.DebugName = prefab != null ? prefab.name : "<null>";
#endif
            var root = prefab.transform;

            IEnumerable<Renderer> renderers;
            var lodGroup = prefab.GetComponentInChildren<LODGroup>(true);
            if (lodGroup != null && lodGroup.lodCount > 0)
            {
                renderers = lodGroup.GetLODs()[0].renderers;
            }
            else
            {
                renderers = prefab.GetComponentsInChildren<MeshRenderer>(true);
            }

            var itemMap = new Dictionary<DrawItemKey, DrawItem>(8);
            foreach (var renderer in renderers)
            {
                if (renderer == null || !renderer.enabled || !IsActiveBelowRoot(renderer.transform, root))
                {
                    continue;
                }

                var filter = renderer.GetComponent<MeshFilter>();
                var mesh = filter != null ? filter.sharedMesh : null;
                if (mesh == null)
                {
                    continue;
                }

                var local = root.worldToLocalMatrix * renderer.transform.localToWorldMatrix;
                var meshBounds = mesh.bounds;
                var materials = renderer.sharedMaterials;
                var castMode = renderer.shadowCastingMode;
                var receiveShadows = renderer.receiveShadows;
                var layer = renderer.gameObject.layer;
                var renderingLayerMask = renderer.renderingLayerMask;

                for (var subMesh = 0; subMesh < mesh.subMeshCount && subMesh < materials.Length; subMesh++)
                {
                    var material = GetInstancedMaterial(materials[subMesh]);
                    if (material == null)
                    {
                        continue;
                    }

                    if (castMode != ShadowCastingMode.Off)
                    {
                        prototype.CastsShadows = true;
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
                        prototype.Items.Add(item);
                    }

                    item.LocalMatrices.Add(local);
                    item.LocalBoundsCenters.Add(meshBounds.center);
                    item.LocalBoundsExtents.Add(meshBounds.extents);
                }
            }

            for (var i = 0; i < prototype.Items.Count; i++)
            {
                var item = prototype.Items[i];
                item.SingleIdentity = item.LocalMatrices.Count == 1 && item.LocalMatrices[0].isIdentity;
            }

            return prototype;
        }

        private void RebuildPrototype(Prototype prototype, Matrix4x4[] matrices)
        {
            ClearPrototypeCells(prototype);
            prototype.ActiveCount = 0;
            prototype.ShiftedSinceLastUpdate = false;

            if (matrices == null || matrices.Length == 0)
            {
                prototype.SlotToCell = Array.Empty<SlotRef>();
                prototype.TrackedSlotLimit = 0;
                prototype.UseCells = false;
                return;
            }

            if (prototype.SlotToCell.Length != matrices.Length)
            {
                prototype.SlotToCell = new SlotRef[matrices.Length];
            }
            else
            {
                Array.Clear(prototype.SlotToCell, 0, prototype.SlotToCell.Length);
            }

            var limit = Mathf.Min(prototype.UsedLength, matrices.Length);
            var activeCount = 0;
            for (var i = 0; i < limit; i++)
            {
                if (!IsZeroMatrix(in matrices[i]))
                {
                    activeCount++;
                }
            }

            prototype.UseCells = activeCount > CellSplitThreshold;
            prototype.TrackedSlotLimit = limit;

            var origin = DistanceDensityOriginOffset;
            for (var slot = 0; slot < limit; slot++)
            {
                var m = matrices[slot];
                if (IsZeroMatrix(in m))
                {
                    continue;
                }

                AddSlot(prototype, slot, in m, origin);
            }
        }

        private void ApplySlotRange(Prototype prototype, Matrix4x4[] matrices, int start, int end)
        {
            var origin = DistanceDensityOriginOffset;
            var slotMap = prototype.SlotToCell;
            var useCells = prototype.UseCells;

            for (var slot = start; slot < end; slot++)
            {
                var m = matrices[slot];
                var existing = slotMap[slot];

                if (IsZeroMatrix(in m))
                {
                    if (existing.Cell != null)
                    {
                        RemoveSlot(prototype, slot, existing);
                    }

                    continue;
                }

                if (existing.Cell == null)
                {
                    AddSlot(prototype, slot, in m, origin);
                    continue;
                }

                // Fast path: unchanged matrix (also hit after AddFloatingOriginOffset).
                if (MatricesEqual(existing.Cell.Source[existing.IndexInCell], in m))
                {
                    continue;
                }

                var absX = m.m03 - origin.x;
                var absZ = m.m23 - origin.z;

                if (useCells)
                {
                    var key = ComputeCellKey(absX, absZ);
                    if (existing.Cell.Key != key)
                    {
                        RemoveSlot(prototype, slot, existing);
                        AddSlotWithAbsolute(prototype, slot, in m, absX, absZ, key);
                        continue;
                    }
                }

                existing.Cell.Source[existing.IndexInCell] = m;
                existing.Cell.Hash[existing.IndexInCell] = ComputeDensityHash(absX, absZ, prototype.DensityParams);
                existing.Cell.Dirty = true;
            }

            PruneEmptyCells(prototype);
        }

        private void AddSlot(Prototype prototype, int slot, in Matrix4x4 m, Vector3 origin)
        {
            var absX = m.m03 - origin.x;
            var absZ = m.m23 - origin.z;
            var key = prototype.UseCells ? ComputeCellKey(absX, absZ) : 0L;
            AddSlotWithAbsolute(prototype, slot, in m, absX, absZ, key);
        }

        private void AddSlotWithAbsolute(Prototype prototype, int slot, in Matrix4x4 m, float absX, float absZ, long key)
        {
            Cell cell;
            if (prototype.UseCells)
            {
                if (!prototype.Cells.TryGetValue(key, out cell))
                {
                    cell = RentCell(key);
                    prototype.Cells.Add(key, cell);
                }
            }
            else
            {
                cell = prototype.SingleCell;
            }

            var index = cell.Source.Count;
            cell.Source.Add(m);
            cell.Slots.Add(slot);
            cell.Hash.Add(ComputeDensityHash(absX, absZ, prototype.DensityParams));
            cell.Dirty = true;

            prototype.SlotToCell[slot] = new SlotRef { Cell = cell, IndexInCell = index };
            prototype.ActiveCount++;
        }

        private void RemoveSlot(Prototype prototype, int slot, SlotRef existing)
        {
            var cell = existing.Cell;
            var index = existing.IndexInCell;
            var last = cell.Source.Count - 1;

            if (index != last)
            {
                var movedSlot = cell.Slots[last];
                cell.Source[index] = cell.Source[last];
                cell.Slots[index] = movedSlot;
                cell.Hash[index] = cell.Hash[last];
                prototype.SlotToCell[movedSlot] = new SlotRef { Cell = cell, IndexInCell = index };
            }

            cell.Source.RemoveAt(last);
            cell.Slots.RemoveAt(last);
            cell.Hash.RemoveAt(last);
            cell.Dirty = true;

            prototype.SlotToCell[slot] = default;
            prototype.ActiveCount--;
        }

        private void PruneEmptyCells(Prototype prototype)
        {
            if (!prototype.UseCells || prototype.Cells.Count == 0)
            {
                return;
            }

            _emptyCellKeys.Clear();
            foreach (var kvp in prototype.Cells)
            {
                if (kvp.Value.Source.Count == 0)
                {
                    _emptyCellKeys.Add(kvp.Key);
                }
            }

            for (var i = 0; i < _emptyCellKeys.Count; i++)
            {
                var key = _emptyCellKeys[i];
                if (prototype.Cells.Remove(key, out var cell))
                {
                    ReturnCell(cell);
                }
            }

            _emptyCellKeys.Clear();
        }

        private void RebalanceCellMode(Prototype prototype)
        {
            if (!prototype.UseCells && prototype.ActiveCount > CellSplitThreshold)
            {
                prototype.UseCells = true;
                var origin = DistanceDensityOriginOffset;
                var single = prototype.SingleCell;
                var count = single.Source.Count;

                for (var i = 0; i < count; i++)
                {
                    var m = single.Source[i];
                    var slot = single.Slots[i];
                    var hash = single.Hash[i];
                    var key = ComputeCellKey(m.m03 - origin.x, m.m23 - origin.z);

                    if (!prototype.Cells.TryGetValue(key, out var cell))
                    {
                        cell = RentCell(key);
                        prototype.Cells.Add(key, cell);
                    }

                    var idx = cell.Source.Count;
                    cell.Source.Add(m);
                    cell.Slots.Add(slot);
                    cell.Hash.Add(hash);
                    cell.Dirty = true;
                    prototype.SlotToCell[slot] = new SlotRef { Cell = cell, IndexInCell = idx };
                }

                ResetCellContents(single);
            }
            else if (prototype.UseCells && prototype.ActiveCount < CellMergeThreshold)
            {
                prototype.UseCells = false;
                var single = prototype.SingleCell;

                foreach (var cell in prototype.Cells.Values)
                {
                    var count = cell.Source.Count;
                    for (var i = 0; i < count; i++)
                    {
                        var slot = cell.Slots[i];
                        var idx = single.Source.Count;
                        single.Source.Add(cell.Source[i]);
                        single.Slots.Add(slot);
                        single.Hash.Add(cell.Hash[i]);
                        prototype.SlotToCell[slot] = new SlotRef { Cell = single, IndexInCell = idx };
                    }

                    ReturnCell(cell);
                }

                prototype.Cells.Clear();
                single.Dirty = true;
            }
        }

        private static void CheckShiftFastPath(Prototype prototype)
        {
            if (!prototype.ShiftedSinceLastUpdate)
            {
                return;
            }

            prototype.ShiftedSinceLastUpdate = false;

#if DEVELOPMENT_BUILD || UNITY_EDITOR
            if (!prototype.UseCells || prototype.Cells.Count < 4)
            {
                return;
            }

            var dirtyCount = 0;
            foreach (var cell in prototype.Cells.Values)
            {
                if (cell.Dirty)
                {
                    dirtyCount++;
                }
            }

            if (dirtyCount * 10 >= prototype.Cells.Count * 9)
            {
                Debug.LogWarning(
                    $"[CellTerrainInstanceRenderer] Floating-origin shift dirtied {dirtyCount}/{prototype.Cells.Count} cells; translate fast path may have missed.");
            }
#endif
        }

        private void RecomputePrototypeHashes(Prototype prototype)
        {
            var origin = DistanceDensityOriginOffset;
            if (prototype.UseCells)
            {
                foreach (var cell in prototype.Cells.Values)
                {
                    RecomputeCellHashes(cell, prototype.DensityParams, origin);
                }
            }
            else
            {
                RecomputeCellHashes(prototype.SingleCell, prototype.DensityParams, origin);
            }
        }

        private static void RecomputeCellHashes(Cell cell, Vector4 densityParams, Vector3 origin)
        {
            var count = cell.Source.Count;
            for (var i = 0; i < count; i++)
            {
                var m = cell.Source[i];
                cell.Hash[i] = ComputeDensityHash(m.m03 - origin.x, m.m23 - origin.z, densityParams);
            }

            if (count > 0)
            {
                cell.Dirty = true;
            }
        }

        private static void MarkAllCellsDirty(Prototype prototype)
        {
            if (prototype.UseCells)
            {
                foreach (var cell in prototype.Cells.Values)
                {
                    if (cell.Source.Count > 0)
                    {
                        cell.Dirty = true;
                    }
                }
            }
            else if (prototype.SingleCell.Source.Count > 0)
            {
                prototype.SingleCell.Dirty = true;
            }
        }

        private static void TranslateCell(Cell cell, List<DrawItem> items, float dx, float dz)
        {
            var count = cell.Source.Count;
            if (count == 0)
            {
                return;
            }

            for (var i = 0; i < count; i++)
            {
                var m = cell.Source[i];
                m.m03 += dx;
                m.m23 += dz;
                cell.Source[i] = m;
            }

            if (!cell.Dirty && cell.Combined != null)
            {
                var packed = cell.PackedCount;
                var itemCount = items.Count;
                for (var itemIndex = 0; itemIndex < itemCount && itemIndex < cell.Combined.Length; itemIndex++)
                {
                    var arr = cell.Combined[itemIndex];
                    if (arr == null)
                    {
                        continue;
                    }

                    var totalMatrices = packed * items[itemIndex].LocalMatrices.Count;
                    for (var k = 0; k < totalMatrices; k++)
                    {
                        arr[k].m03 += dx;
                        arr[k].m23 += dz;
                    }
                }

                var bounds = cell.WorldBounds;
                var center = bounds.center;
                bounds.center = new Vector3(center.x + dx, center.y, center.z + dz);
                cell.WorldBounds = bounds;
            }
        }

        private void PackDirtyCell(Cell cell, Prototype prototype)
        {
            cell.Dirty = false;
            var count = cell.Source.Count;
            cell.PackedCount = count;
            if (count == 0 || prototype.Items.Count == 0)
            {
                cell.WorldBounds = default;
                return;
            }

            var sortByHash = prototype.UseCells && prototype.FarFraction < 1f && prototype.DensityParams.x > 0f && prototype.DensityParams.y > 0f;
            cell.IsSortedByHash = sortByHash;

            if (sortByHash)
            {
                EnsureArrayCapacity(ref cell.SortedOrder, count);
                EnsureArrayCapacity(ref cell.SortedHash, count);
                for (var i = 0; i < count; i++)
                {
                    cell.SortedOrder[i] = i;
                }

                _hashComparer.Hashes = cell.Hash;
                Array.Sort(cell.SortedOrder, 0, count, _hashComparer);
                _hashComparer.Hashes = null;

                for (var i = 0; i < count; i++)
                {
                    cell.SortedHash[i] = cell.Hash[cell.SortedOrder[i]];
                }
            }

            var itemCount = prototype.Items.Count;
            if (cell.Combined == null || cell.Combined.Length != itemCount)
            {
                ReturnCombinedArrays(cell);
                cell.Combined = new Matrix4x4[itemCount][];
            }

            var min = new Vector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
            var max = new Vector3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);

            for (var itemIndex = 0; itemIndex < itemCount; itemIndex++)
            {
                var item = prototype.Items[itemIndex];
                var subCount = item.LocalMatrices.Count;
                var arr = EnsurePooledMatrixArray(ref cell.Combined[itemIndex], count * subCount);

                if (item.SingleIdentity)
                {
                    var c = item.LocalBoundsCenters[0];
                    var e = item.LocalBoundsExtents[0];
                    for (var k = 0; k < count; k++)
                    {
                        var srcIndex = sortByHash ? cell.SortedOrder[k] : k;
                        var m = cell.Source[srcIndex];
                        arr[k] = m;
                        ExpandWorldBounds(m, c, e, ref min, ref max);
                    }
                }
                else
                {
                    // Instance-major packing so distance-density thinning keeps exact prefix [0 .. visibleCount * subCount).
                    var outIdx = 0;
                    for (var k = 0; k < count; k++)
                    {
                        var srcIndex = sortByHash ? cell.SortedOrder[k] : k;
                        var baseMat = cell.Source[srcIndex];
                        for (var s = 0; s < subCount; s++)
                        {
                            var m = baseMat * item.LocalMatrices[s];
                            arr[outIdx++] = m;
                            ExpandWorldBounds(m, item.LocalBoundsCenters[s], item.LocalBoundsExtents[s], ref min, ref max);
                        }
                    }
                }
            }

            var boundsCenter = (min + max) * 0.5f;
            var boundsSize = max - min;
            cell.WorldBounds = new Bounds(boundsCenter, boundsSize);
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

        private void Draw()
        {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            ActiveInstance = this;
            var startTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            _currentFrameStats = default;
            _currentFrameStats.TotalPrototypes = _prototypes.Count;
#endif
            var cam = GetMainCamera();
            var hasCamera = cam != null;
            var camPos = Vector3.zero;
            var shadowDistance = 0f;
            var maxShadowCullDistSq = float.PositiveInfinity;
            if (hasCamera)
            {
                camPos = cam.transform.position;
                GeometryUtility.CalculateFrustumPlanes(cam, _frustumPlanes);
                shadowDistance = GetActiveShadowDistance();
                if (shadowDistance <= 0f)
                {
                    maxShadowCullDistSq = 0f;
                }
                else
                {
                    var maxDist = shadowDistance + OffScreenShadowCullMargin;
                    maxShadowCullDistSq = maxDist * maxDist;
                }
            }

            foreach (var prototype in _prototypes.Values)
            {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
                prototype.LastOnScreenCells = 0;
                prototype.LastOffScreenShadowCells = 0;
                prototype.LastCulledCells = 0;
                prototype.LastOnScreenCalls = 0;
                prototype.LastOffScreenShadowCalls = 0;
                prototype.LastOnScreenInstances = 0;
                prototype.LastOffScreenShadowInstances = 0;
#endif
                if (prototype.ActiveCount == 0 || prototype.Items.Count == 0)
                {
                    continue;
                }

#if UNITY_EDITOR || DEVELOPMENT_BUILD
                _currentFrameStats.ActivePrototypes++;
                _currentFrameStats.TotalCells += prototype.UseCells ? prototype.Cells.Count : 1;
#endif

                if (prototype.UseCells)
                {
                    foreach (var cell in prototype.Cells.Values)
                    {
                        DrawCell(cell, prototype, hasCamera, camPos, maxShadowCullDistSq);
                    }
                }
                else
                {
                    DrawCell(prototype.SingleCell, prototype, hasCamera, camPos, maxShadowCullDistSq);
                }
            }
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            var elapsedTicks = System.Diagnostics.Stopwatch.GetTimestamp() - startTicks;
            _currentFrameStats.DrawCpuMs = elapsedTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            _lastFrameStats = _currentFrameStats;
#endif
        }

        private void DrawCell(Cell cell, Prototype prototype, bool hasCamera, Vector3 camPos, float maxShadowCullDistSq)
        {
            if (cell.Dirty)
            {
                PackDirtyCell(cell, prototype);
#if UNITY_EDITOR || DEVELOPMENT_BUILD
                _currentFrameStats.DirtyCellsPacked++;
#endif
            }

            var packedCount = cell.PackedCount;
            if (packedCount == 0)
            {
                return;
            }

            var onScreen = !hasCamera || GeometryUtility.TestPlanesAABB(_frustumPlanes, cell.WorldBounds);
            if (!onScreen)
            {
                if (!prototype.CastsShadows || (hasCamera && (maxShadowCullDistSq <= 0f || cell.WorldBounds.SqrDistance(camPos) > maxShadowCullDistSq)))
                {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
                    _currentFrameStats.CulledCells++;
                    prototype.LastCulledCells++;
#endif
                    return;
                }
            }

            var visibleCount = packedCount;
            if (hasCamera && prototype.UseCells && cell.IsSortedByHash && prototype.FarFraction < 1f)
            {
                var distance = Vector3.Distance(camPos, cell.WorldBounds.center);
                if (distance > prototype.DensityParams.z)
                {
                    var t = Smoothstep(prototype.DensityParams.z, prototype.DensityParams.w, distance);
                    var threshold = Mathf.Lerp(1f, prototype.FarFraction, t);
                    visibleCount = LowerBound(cell.SortedHash, packedCount, threshold);
                    if (visibleCount == 0)
                    {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
                        _currentFrameStats.CulledCells++;
                        prototype.LastCulledCells++;
#endif
                        return;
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

            var items = prototype.Items;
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

                var matrices = cell.Combined[i];
                var totalMatrices = visibleCount * item.LocalMatrices.Count;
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

#if UNITY_EDITOR || DEVELOPMENT_BUILD
        internal void CollectPrototypeSnapshots(List<PrototypeSnapshot> output)
        {
            output.Clear();
            foreach (var kv in _prototypes)
            {
                var prefab = kv.Key;
                var p = kv.Value;
                if (p.ActiveCount == 0 || p.Items.Count == 0)
                {
                    continue;
                }

                long trisPerInstance = 0;
                for (var i = 0; i < p.Items.Count; i++)
                {
                    var item = p.Items[i];
                    if (item.Mesh != null && item.SubMesh < item.Mesh.subMeshCount)
                    {
                        trisPerInstance += (item.Mesh.GetIndexCount(item.SubMesh) / 3) * item.LocalMatrices.Count;
                    }
                }

                output.Add(new PrototypeSnapshot
                {
                    Name = prefab != null ? prefab.name : (p.DebugName ?? "<null>"),
                    SubMeshItems = p.Items.Count,
                    ActiveInstances = p.ActiveCount,
                    CellCount = p.UseCells ? p.Cells.Count : 1,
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

        private static long ComputeCellKey(float absX, float absZ)
        {
            var size = ActiveCellSize;
            var cx = Mathf.FloorToInt(absX / size);
            var cz = Mathf.FloorToInt(absZ / size);
            return ((long)cx << 32) | (uint)cz;
        }

        private static float ComputeDensityHash(float absX, float absZ, Vector4 densityParams)
        {
            if (densityParams.x <= 0f || densityParams.y <= 0f)
            {
                return 0f;
            }

            var gx = (int)Math.Round(absX / densityParams.x, MidpointRounding.AwayFromZero);
            var gz = (int)Math.Round(absZ / densityParams.y, MidpointRounding.AwayFromZero);

            unchecked
            {
                var hash = (uint)gx * 0x9E3779B9u ^ (uint)gz * 0x85EBCA6Bu;
                hash ^= hash >> 16;
                hash *= 0x7FEB352Du;
                hash ^= hash >> 15;
                hash *= 0x846CA68Bu;
                hash ^= hash >> 16;
                return (hash & 0xFFFFFFu) * (1f / 16777216f);
            }
        }

        private static float Smoothstep(float edge0, float edge1, float x)
        {
            var denom = edge1 - edge0;
            if (denom <= 0f)
            {
                return x >= edge1 ? 1f : 0f;
            }

            var t = Mathf.Clamp01((x - edge0) / denom);
            return t * t * (3f - 2f * t);
        }

        private static int LowerBound(float[] sorted, int count, float threshold)
        {
            var lo = 0;
            var hi = count;
            while (lo < hi)
            {
                var mid = lo + ((hi - lo) >> 1);
                if (sorted[mid] < threshold)
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid;
                }
            }

            return lo;
        }

        private static bool IsZeroMatrix(in Matrix4x4 m) =>
            m.m33 == 0f && m.m00 == 0f && m.m11 == 0f && m.m22 == 0f;

        private static bool MatricesEqual(in Matrix4x4 a, in Matrix4x4 b) =>
            a.m00 == b.m00 && a.m01 == b.m01 && a.m02 == b.m02 && a.m03 == b.m03 &&
            a.m10 == b.m10 && a.m11 == b.m11 && a.m12 == b.m12 && a.m13 == b.m13 &&
            a.m20 == b.m20 && a.m21 == b.m21 && a.m22 == b.m22 && a.m23 == b.m23 &&
            a.m30 == b.m30 && a.m31 == b.m31 && a.m32 == b.m32 && a.m33 == b.m33;

        private static void EnsureArrayCapacity<T>(ref T[] array, int required)
        {
            if (array != null && array.Length >= required)
            {
                return;
            }

            var capacity = NextPowerOfTwo(required);
            array = new T[capacity];
        }

        private Matrix4x4[] EnsurePooledMatrixArray(ref Matrix4x4[] current, int required)
        {
            if (current != null && current.Length >= required)
            {
                return current;
            }

            if (current != null)
            {
                ReturnMatrixArray(current);
            }

            current = RentMatrixArray(NextPowerOfTwo(required));
            return current;
        }

        private Matrix4x4[] RentMatrixArray(int capacity)
        {
            if (_matrixArrayPool.TryGetValue(capacity, out var stack) && stack.Count > 0)
            {
                return stack.Pop();
            }

            return new Matrix4x4[capacity];
        }

        private void ReturnMatrixArray(Matrix4x4[] array)
        {
            if (array == null || array.Length == 0)
            {
                return;
            }

            if (!_matrixArrayPool.TryGetValue(array.Length, out var stack))
            {
                stack = new Stack<Matrix4x4[]>();
                _matrixArrayPool.Add(array.Length, stack);
            }

            stack.Push(array);
        }

        private void ReturnCombinedArrays(Cell cell)
        {
            if (cell.Combined == null)
            {
                return;
            }

            for (var i = 0; i < cell.Combined.Length; i++)
            {
                ReturnMatrixArray(cell.Combined[i]);
                cell.Combined[i] = null;
            }
        }

        private Cell RentCell(long key)
        {
            var cell = _cellPool.Count > 0 ? _cellPool.Pop() : new Cell();
            cell.Key = key;
            return cell;
        }

        private void ReturnCell(Cell cell)
        {
            ResetCellContents(cell);
            _cellPool.Push(cell);
        }

        private void ResetCellContents(Cell cell)
        {
            cell.Source.Clear();
            cell.Slots.Clear();
            cell.Hash.Clear();
            ReturnCombinedArrays(cell);
            cell.PackedCount = 0;
            cell.IsSortedByHash = false;
            cell.WorldBounds = default;
            cell.Dirty = false;
        }

        private void ClearPrototypeCells(Prototype prototype)
        {
            ResetCellContents(prototype.SingleCell);
            foreach (var cell in prototype.Cells.Values)
            {
                ReturnCell(cell);
            }

            prototype.Cells.Clear();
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

        private void EnsureDriver()
        {
            if (_driver != null || !Application.isPlaying)
            {
                return;
            }

            var go = new GameObject(nameof(CellTerrainInstanceRenderer)) { hideFlags = HideFlags.DontSave };
            _driver = go.AddComponent<Driver>();
            _driver.Owner = this;
        }

        private sealed class Driver : MonoBehaviour
        {
            public CellTerrainInstanceRenderer Owner;

            private void LateUpdate() => Owner?.Draw();

#if UNITY_EDITOR || DEVELOPMENT_BUILD
            private void OnDestroy()
            {
                if (ActiveInstance == Owner)
                {
                    ActiveInstance = null;
                }
            }
#endif
        }
    }
}
