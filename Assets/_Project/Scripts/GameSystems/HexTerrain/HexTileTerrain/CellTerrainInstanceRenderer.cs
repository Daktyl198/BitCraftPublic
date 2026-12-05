using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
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
        private const float CellSize = 64f;
        private const int CellSplitThreshold = 128;
        private const int CellMergeThreshold = 64;

        private sealed class DrawItem
        {
            public Mesh Mesh;
            public int SubMesh;
            public RenderParams Params;
            public Matrix4x4 Local;
            public bool IsIdentity;
            public Vector3 LocalBoundsCenter;
            public Vector3 LocalBoundsExtents;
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
        }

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
                        TranslateCell(cell, prototype.Items.Count, dx, dz);
                    }
                }
                else
                {
                    TranslateCell(prototype.SingleCell, prototype.Items.Count, dx, dz);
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
                for (var subMesh = 0; subMesh < mesh.subMeshCount && subMesh < materials.Length; subMesh++)
                {
                    var material = GetInstancedMaterial(materials[subMesh]);
                    if (material == null)
                    {
                        continue;
                    }

                    var castMode = renderer.shadowCastingMode;
                    if (castMode != ShadowCastingMode.Off)
                    {
                        prototype.CastsShadows = true;
                    }

                    prototype.Items.Add(new DrawItem
                    {
                        Mesh = mesh,
                        SubMesh = subMesh,
                        Local = local,
                        IsIdentity = local.isIdentity,
                        LocalBoundsCenter = meshBounds.center,
                        LocalBoundsExtents = meshBounds.extents,
                        Params = new RenderParams(material)
                        {
                            shadowCastingMode = castMode,
                            receiveShadows = renderer.receiveShadows,
                            layer = renderer.gameObject.layer,
                        },
                    });
                }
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

        private static void TranslateCell(Cell cell, int itemCount, float dx, float dz)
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
                for (var itemIndex = 0; itemIndex < itemCount && itemIndex < cell.Combined.Length; itemIndex++)
                {
                    var arr = cell.Combined[itemIndex];
                    if (arr == null)
                    {
                        continue;
                    }

                    for (var k = 0; k < packed; k++)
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
                var arr = EnsurePooledMatrixArray(ref cell.Combined[itemIndex], count);
                var c = item.LocalBoundsCenter;
                var e = item.LocalBoundsExtents;
                var isIdentity = item.IsIdentity;
                var local = item.Local;

                for (var k = 0; k < count; k++)
                {
                    var srcIndex = sortByHash ? cell.SortedOrder[k] : k;
                    var m = cell.Source[srcIndex];
                    if (!isIdentity)
                    {
                        m *= local;
                    }

                    arr[k] = m;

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
            }

            var boundsCenter = (min + max) * 0.5f;
            var boundsSize = max - min;
            cell.WorldBounds = new Bounds(boundsCenter, boundsSize);
        }

        private void Draw()
        {
            var cam = GetMainCamera();
            var hasCamera = cam != null;
            var camPos = Vector3.zero;
            if (hasCamera)
            {
                camPos = cam.transform.position;
                GeometryUtility.CalculateFrustumPlanes(cam, _frustumPlanes);
            }

            foreach (var prototype in _prototypes.Values)
            {
                if (prototype.ActiveCount == 0 || prototype.Items.Count == 0)
                {
                    continue;
                }

                if (prototype.UseCells)
                {
                    foreach (var cell in prototype.Cells.Values)
                    {
                        DrawCell(cell, prototype, hasCamera, camPos);
                    }
                }
                else
                {
                    DrawCell(prototype.SingleCell, prototype, hasCamera, camPos);
                }
            }
        }

        private void DrawCell(Cell cell, Prototype prototype, bool hasCamera, Vector3 camPos)
        {
            if (cell.Dirty)
            {
                PackDirtyCell(cell, prototype);
            }

            var packedCount = cell.PackedCount;
            if (packedCount == 0)
            {
                return;
            }

            var onScreen = !hasCamera || GeometryUtility.TestPlanesAABB(_frustumPlanes, cell.WorldBounds);
            if (!onScreen && !prototype.CastsShadows)
            {
                return;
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
                        return;
                    }
                }
            }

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
                for (var start = 0; start < visibleCount; start += MaxInstancesPerCall)
                {
                    var count = Mathf.Min(MaxInstancesPerCall, visibleCount - start);
                    Graphics.RenderMeshInstanced(rp, item.Mesh, item.SubMesh, matrices, count, start);
                }
            }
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
            var cx = Mathf.FloorToInt(absX / CellSize);
            var cz = Mathf.FloorToInt(absZ / CellSize);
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
        }
    }
}
