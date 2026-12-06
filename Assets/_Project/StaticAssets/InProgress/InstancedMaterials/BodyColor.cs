using lisandroct.Core.Utils;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;

public class BodyColor : MonoBehaviour
{
    List<Material> matArray;
    private readonly HashSet<Material> _ownedMaterials = new HashSet<Material>();

    public Color selectedColor;

    public bool ApplyClamp;

    [SerializeField]
    [MinMax(0, 1)]
    private Vector2 _h = new Vector2(0, 1);
    public Vector2 H => _h;

    [SerializeField]
    [MinMax(0, 1)]
    private Vector2 _s = new Vector2(0, 1);
    public Vector2 S => _s;

    [SerializeField]
    [MinMax(0, 1)]
    private Vector2 _v = new Vector2(0, 1);
    public Vector2 V => _v;

    private void Start()
    {
        UpdateCharacterColor();
    }

    private static bool IsBodyColorMaterialName(string materialName)
    {
        return materialName == "Base_Body" ||
               materialName == "Base_Body (Instance)" ||
               materialName.StartsWith("Mask_") ||
               materialName.StartsWith("mask_");
    }

    void CacheMaterialArray()
    {
        matArray = new List<Material>();
        Renderer[] r_Array = GetComponentsInChildren<Renderer>();
        foreach (Renderer r in r_Array)
        {
            Material[] shared = r.sharedMaterials;
            bool hasMatch = false;
            for (int i = 0; i < shared.Length; i++)
            {
                if (shared[i] != null && IsBodyColorMaterialName(shared[i].name))
                {
                    hasMatch = true;
                    break;
                }
            }

            if (!hasMatch)
            {
                continue;
            }

            Material[] instanced = r.materials;
            for (int i = 0; i < instanced.Length; i++)
            {
                Material m = instanced[i];
                if (m == null)
                {
                    continue;
                }

                if (i < shared.Length && !ReferenceEquals(m, shared[i]))
                {
                    _ownedMaterials.Add(m);
                }

                if (IsBodyColorMaterialName(m.name))
                {
                    matArray.Add(m);
                }
            }
        }
        //Debug.Log($"Material Count: {matArray.Count}");
    }

    private void OnDestroy()
    {
        foreach (Material m in _ownedMaterials)
        {
            if (m != null)
            {
                Destroy(m);
            }
        }
        _ownedMaterials.Clear();
    }

    Color ClampColor(Color unclampedColor)
    {
        //clamp color to selected HSV range
        Color.RGBToHSV(unclampedColor, out float h, out float s, out float v);
        h = Mathf.Clamp(h, _h.x, _h.y);
        s = Mathf.Clamp(s, _s.x, _s.y);
        v = Mathf.Clamp(v, _v.x, _v.y);
        return Color.HSVToRGB(h, s, v);
    }

    public void SetBodyColor(Color color)
    {
        selectedColor = (ApplyClamp) ? ClampColor(color) : color;
    }

    public void UpdateCharacterColor()
    {
        CacheMaterialArray();
        Color appliedColor = selectedColor;
        if (ApplyClamp)
        {
            appliedColor = ClampColor(appliedColor);
        }
        foreach (Material m in matArray)
        {
            m.color = appliedColor;
        }
    }
}