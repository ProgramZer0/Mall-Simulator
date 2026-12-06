using UnityEngine;

/// <summary>
/// On a built wall with a wall kit on either face (added by its store): builds each face's kit row, and builds
/// it again whenever windows or doors cut the wall, so the kit is cut around them too. The rows sit beside the
/// wall (under the store's built-wall holder) and go when the wall does.
/// </summary>
public class BuiltWallKits : MonoBehaviour
{
    private StorePlot plot;
    private BuiltWall wall;
    private CuttableWall cuttable;
    private readonly GameObject[] rows = new GameObject[2];

    /// <summary>Which wall's kits these are (and which face a row is: 0 right of a to b, 1 left).</summary>
    public StorePlot Plot => plot;
    public int WallId => wall.id;

    public void Set(StorePlot owner, BuiltWall w, CuttableWall wallCut)
    {
        plot = owner;
        wall = w;
        cuttable = wallCut;
        if (cuttable != null) cuttable.Recut += Build;
        Build();
    }

    private void Build()
    {
        if (plot == null) return;
        for (int side = 0; side < 2; side++)
        {
            if (rows[side] != null) { MeshPlaneClip.Forget(rows[side]); Destroy(rows[side]); }
            rows[side] = plot.BuildBuiltWallKit(wall, side, cuttable);
            if (rows[side] == null) continue;
            rows[side].transform.SetParent(transform.parent, true);
            rows[side].SetActive(gameObject.activeInHierarchy);
        }
    }

    private void OnEnable() { foreach (var r in rows) if (r != null) r.SetActive(true); }
    private void OnDisable() { foreach (var r in rows) if (r != null) r.SetActive(false); }

    private void OnDestroy()
    {
        if (cuttable != null) cuttable.Recut -= Build;
        foreach (var r in rows) if (r != null) { MeshPlaneClip.Forget(r); Destroy(r); }
    }
}
