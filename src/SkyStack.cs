using System.Collections.Generic;
using UnityEngine;

// SKY STACK — a 3D timing-stack tower (Ketchapp "Stack" family): a neon slab slides back and forth
// over the top of your tower on a single axis; ONE tap drops it. The part that overlaps the block
// below stays, the overhang is SLICED off and tumbles away — so a sloppy drop shrinks your footprint
// and a clean one keeps it. Axis alternates X/Z each layer for real 3D depth.
//
// This studio's identity for the family (built fresh, not a vanilla clone):
//   * PERFECT LOCK + REGROW: nail the centre (within a tight window) and the slab snaps flush, no
//     slice, and the footprint GROWS BACK a little — the addictive recovery hook. Consecutive
//     perfects ring a rising musical scale.
//   * FEVER OVERDRIVE: a streak of perfects ignites FEVER (score x2, golden bloom, shockwave rings)
//     that ends the instant you slice — pure risk/reward on top of the one-tap core.
//   * ALTITUDE WIND: from high up the slab's slide path sways like a crane in the wind, so timing
//     the turn-arounds gets harder with height — a fair, readable difficulty ramp beyond raw speed.
//
// 100% code-generated so it renders reliably in WebGL with engine-code stripping disabled:
//   NO Rigidbody / NO colliders anywhere — the slab, placed blocks, sliced chunks and shock rings
//   are pure Transform-driven and every test is arithmetic overlap (coin-cruiser lesson). Sliced
//   chunks fall by hand-integrated gravity + spin. Juice supplies strip-safe FX/BGM. The default
//   scene camera/light are stripped and rebuilt so we never double-light or shoot the wrong camera.
public class SkyStack : MonoBehaviour
{
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap()
    {
        Application.runInBackground = true;
        var go = new GameObject("__SkyStack");
        go.AddComponent<SkyStack>();
        DontDestroyOnLoad(go);
    }

    // ---- tuning ----
    const float BASE       = 3.4f;    // starting footprint (x & z)
    const float H          = 0.62f;   // slab thickness
    const float RANGE      = 3.9f;    // slide half-range
    const float SPD_BASE   = 3.0f;    // slide speed (units/s) at height 0
    const float SPD_MAX    = 8.6f;
    const float PERFECT_EPS= 0.17f;   // centre window for a PERFECT lock
    const float GROW       = 0.24f;   // footprint regrown on a perfect
    const float MAX_DT     = 0.05f;
    const int   KEEP_BLOCKS= 34;      // placed blocks kept in scene (older ones fall out of view)

    enum State { Playing, Over }
    State state = State.Playing;

    // ---------------------------------------------------------------- entities
    class Chunk { public Transform tr; public Vector3 vel; public Vector3 spin; public float life; public Material mat; public Color col; }
    class Ring  { public Transform tr; public float r, maxR, life, maxLife; public Material mat; public Color col; }

    readonly List<Transform> blocks = new List<Transform>();  // placed tower blocks (visual)
    readonly List<Chunk> chunks = new List<Chunk>();
    readonly List<Ring>  rings  = new List<Ring>();

    // ---------------------------------------------------------------- scene refs
    Transform cam; Camera camComp;
    Transform slab; Material slabMat;             // the moving slab (reused across layers)
    Transform ground;
    Light sun;
    TextMesh hudScore, hudBest, comboText, banner, dbg, hint;
    Transform feverTint;

    // ---------------------------------------------------------------- run state
    float cx, cz;            // current top-block centre (x,z)
    float sizeX, sizeZ;      // current footprint
    float topY;             // current top-block centre y
    int   layer;            // number of placed blocks (base = 1)
    int   axis;             // 0 = slide along X, 1 = along Z
    float slidePhase;       // accumulates for ping-pong
    float slideDir = 1f;
    float curOff;           // slab's current offset from centre along active axis

    int score, best, comboP;
    bool fever; float feverFlash;
    float runTime;

    // input
    bool ptrDown, ptrWasDown; bool dropQueued;
    bool attract = true; float attractTimer;

    // camera
    Vector3 camVel; float shakeT;
    float halfH = 6f, halfW = 9f, hudScale = 1f;
    const float HUD_Z = 7f, FOV = 42f;
    bool showDbg; float fps; float bannerTimer, overTimer;

    // ===================================================================== boot
    void Start()
    {
        foreach (var c in FindObjectsByType<Camera>(FindObjectsSortMode.None)) Destroy(c.gameObject);
        foreach (var l in FindObjectsByType<Light>(FindObjectsSortMode.None)) Destroy(l.gameObject);
        foreach (var mr in FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None))
            if (mr.gameObject.name == "Cube" || mr.gameObject.name == "Sphere") Destroy(mr.gameObject);

        best = PlayerPrefs.GetInt("skystack_best", 0);

        BuildEnvironment();
        BuildCamera();
        BuildSky();
        BuildGround();
        BuildSlab();
        BuildHud();
        ResetRun();
    }

    // ===================================================================== materials
    static Material Mat(Color c, float metallic, float smooth, float emi)
    {
        var sh = Shader.Find("Universal Render Pipeline/Lit");
        if (sh == null) sh = Shader.Find("Standard");
        var m = new Material(sh);
        if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
        if (m.HasProperty("_Color")) m.SetColor("_Color", c);
        if (m.HasProperty("_Metallic")) m.SetFloat("_Metallic", metallic);
        if (m.HasProperty("_Smoothness")) m.SetFloat("_Smoothness", smooth);
        if (m.HasProperty("_Glossiness")) m.SetFloat("_Glossiness", smooth);
        if (emi > 0f && m.HasProperty("_EmissionColor"))
        {
            m.EnableKeyword("_EMISSION");
            m.SetColor("_EmissionColor", c * emi);
        }
        return m;
    }

    // Full-bright unlit material (Sprites/Default is guaranteed present in the WebGL build; URP/Unlit
    // gets stripped -> Shader.Find null). Used for glow: sky, moon, shock rings, fever tint.
    static Material MatUnlit(Color c)
    {
        var sh = Shader.Find("Sprites/Default");
        if (sh == null) sh = Shader.Find("Universal Render Pipeline/Lit");
        var m = new Material(sh) { color = c };
        if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
        return m;
    }

    static void NoCollide(GameObject g) { var c = g.GetComponent<Collider>(); if (c) Destroy(c); }

    static Color HueColor(int lyr)
    {
        float h = Mathf.Repeat(0.55f + lyr * 0.037f, 1f);   // start cyan, drift smoothly through the wheel
        return Color.HSVToRGB(h, 0.72f, 0.98f);             // punchy neon, not washed-out
    }

    // ===================================================================== environment
    void BuildEnvironment()
    {
        sun = new GameObject("Sun").AddComponent<Light>();
        sun.type = LightType.Directional;
        sun.color = new Color(0.78f, 0.85f, 1f);
        sun.intensity = 1.0f;
        sun.transform.rotation = Quaternion.Euler(48f, -34f, 0f);
        sun.shadows = LightShadows.None;

        RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Trilight;
        RenderSettings.ambientSkyColor     = new Color(0.30f, 0.36f, 0.58f);
        RenderSettings.ambientEquatorColor = new Color(0.14f, 0.16f, 0.30f);
        RenderSettings.ambientGroundColor  = new Color(0.03f, 0.03f, 0.08f);

        RenderSettings.fog = true;
        RenderSettings.fogMode = FogMode.Linear;
        RenderSettings.fogColor = new Color(0.05f, 0.06f, 0.14f);
        RenderSettings.fogStartDistance = 22f;
        RenderSettings.fogEndDistance = 78f;
    }

    void BuildCamera()
    {
        var cgo = new GameObject("MainCamera");
        cgo.tag = "MainCamera";
        camComp = cgo.AddComponent<Camera>();
        camComp.clearFlags = CameraClearFlags.SolidColor;
        camComp.backgroundColor = new Color(0.04f, 0.05f, 0.12f);
        camComp.fieldOfView = FOV;
        camComp.farClipPlane = 220f;
        cgo.AddComponent<AudioListener>();
        cam = cgo.transform;
        cam.position = new Vector3(9f, 8f, -11f);
        cam.LookAt(Vector3.zero);
    }

    // gradient night sky + stars, parented to the camera so it always fills the frame
    void BuildSky()
    {
        var tex = MakeSkyTex();
        var q = GameObject.CreatePrimitive(PrimitiveType.Quad);
        NoCollide(q);
        q.name = "Sky";
        var m = MatUnlit(Color.white);
        m.mainTexture = tex;
        q.GetComponent<Renderer>().sharedMaterial = m;
        q.transform.SetParent(cam, false);
        q.transform.localPosition = new Vector3(0f, 0f, 140f);
        q.transform.localRotation = Quaternion.identity;
        q.transform.localScale = new Vector3(420f, 260f, 1f);

        // a soft glowing moon high in the sky
        var moon = GameObject.CreatePrimitive(PrimitiveType.Quad);
        NoCollide(moon);
        moon.name = "Moon";
        var mm = MatUnlit(new Color(1f, 0.96f, 0.86f));
        mm.mainTexture = MakeDiscTex();
        moon.GetComponent<Renderer>().sharedMaterial = mm;
        moon.transform.SetParent(cam, false);
        moon.transform.localPosition = new Vector3(-42f, 30f, 135f);
        moon.transform.localRotation = Quaternion.identity;
        moon.transform.localScale = new Vector3(34f, 34f, 1f);
    }

    static Texture2D MakeSkyTex()
    {
        int W = 128, Hh = 256;
        var t = new Texture2D(W, Hh, TextureFormat.RGBA32, false);
        var top = new Color(0.03f, 0.03f, 0.11f);
        var mid = new Color(0.08f, 0.09f, 0.24f);
        var bot = new Color(0.16f, 0.10f, 0.28f);   // faint aurora warmth near the horizon
        var rnd = new System.Random(12345);
        for (int y = 0; y < Hh; y++)
        {
            float f = y / (float)(Hh - 1);
            Color c = f < 0.5f ? Color.Lerp(bot, mid, f * 2f) : Color.Lerp(mid, top, (f - 0.5f) * 2f);
            for (int x = 0; x < W; x++) t.SetPixel(x, y, c);
        }
        // stars, denser up high
        for (int i = 0; i < 260; i++)
        {
            int x = rnd.Next(W);
            int y = rnd.Next(Hh / 3, Hh);
            float b = 0.5f + (float)rnd.NextDouble() * 0.5f;
            var s = new Color(b, b, b * 0.95f + 0.05f);
            t.SetPixel(x, y, s);
        }
        t.Apply(); t.wrapMode = TextureWrapMode.Clamp; t.filterMode = FilterMode.Bilinear;
        return t;
    }

    static Texture2D MakeDiscTex()
    {
        int S = 96; var t = new Texture2D(S, S, TextureFormat.RGBA32, false);
        Vector2 c = new Vector2(S * 0.5f, S * 0.5f);
        for (int y = 0; y < S; y++)
            for (int x = 0; x < S; x++)
            {
                float d = Vector2.Distance(new Vector2(x + 0.5f, y + 0.5f), c) / (S * 0.5f);
                float core = d < 0.62f ? 1f : 0f;
                float halo = Mathf.Exp(-((d - 0.62f) * (d - 0.62f)) / 0.03f) * 0.5f;
                float a = Mathf.Clamp01(core + halo);
                t.SetPixel(x, y, new Color(1f, 1f, 1f, a));
            }
        t.Apply(); t.wrapMode = TextureWrapMode.Clamp; t.filterMode = FilterMode.Bilinear;
        return t;
    }

    void BuildGround()
    {
        ground = GameObject.CreatePrimitive(PrimitiveType.Quad).transform;
        NoCollide(ground.gameObject);
        ground.name = "Ground";
        ground.rotation = Quaternion.Euler(90f, 0f, 0f);
        ground.localScale = Vector3.one * 120f;
        var grid = MakeGridTex();
        var m = Mat(new Color(0.07f, 0.09f, 0.17f), 0f, 0.2f, 0.5f);
        if (m.HasProperty("_BaseMap")) m.SetTexture("_BaseMap", grid);
        if (m.HasProperty("_MainTex")) m.SetTexture("_MainTex", grid);
        m.mainTextureScale = new Vector2(40f, 40f);
        if (m.HasProperty("_EmissionMap")) m.SetTexture("_EmissionMap", grid);
        if (m.HasProperty("_EmissionColor")) m.SetColor("_EmissionColor", new Color(0.16f, 0.24f, 0.5f));
        ground.GetComponent<Renderer>().sharedMaterial = m;
        ground.position = new Vector3(0f, -H * 0.5f - 0.02f, 0f);
    }

    static Texture2D MakeGridTex()
    {
        int S = 128; var t = new Texture2D(S, S);
        var bg = new Color(0.05f, 0.06f, 0.13f);
        var line = new Color(0.18f, 0.24f, 0.46f);
        for (int y = 0; y < S; y++)
            for (int x = 0; x < S; x++)
                t.SetPixel(x, y, (x < 2 || y < 2) ? line : bg);
        t.Apply(); t.wrapMode = TextureWrapMode.Repeat; t.filterMode = FilterMode.Bilinear;
        return t;
    }

    void BuildSlab()
    {
        var g = GameObject.CreatePrimitive(PrimitiveType.Cube);
        NoCollide(g);
        g.name = "Slab";
        slabMat = Mat(Color.white, 0.1f, 0.55f, 0.4f);
        g.GetComponent<Renderer>().sharedMaterial = slabMat;
        slab = g.transform;
    }

    static Mesh RingMesh(float inner, float outer, int seg)
    {
        var v = new Vector3[seg * 2]; var tri = new int[seg * 6];
        for (int i = 0; i < seg; i++)
        {
            float a = i * Mathf.PI * 2f / seg, c = Mathf.Cos(a), s = Mathf.Sin(a);
            v[i * 2]     = new Vector3(c * outer, 0f, s * outer);
            v[i * 2 + 1] = new Vector3(c * inner, 0f, s * inner);
        }
        for (int i = 0; i < seg; i++)
        {
            int a = i * 2, b = ((i + 1) % seg) * 2, t = i * 6;
            tri[t] = a; tri[t + 1] = a + 1; tri[t + 2] = b;
            tri[t + 3] = b; tri[t + 4] = a + 1; tri[t + 5] = b + 1;
        }
        var m = new Mesh(); m.vertices = v; m.triangles = tri; m.RecalculateNormals(); m.RecalculateBounds();
        return m;
    }

    // ===================================================================== HUD
    TextMesh MakeText(float size, Color c, TextAnchor anchor, TextAlignment align)
    {
        var t = new GameObject("T").AddComponent<TextMesh>();
        t.fontSize = 96; t.characterSize = size; t.color = c; t.anchor = anchor;
        t.alignment = align;
        t.transform.SetParent(cam, false);
        t.transform.localRotation = Quaternion.identity;
        return t;
    }

    void BuildHud()
    {
        hudScore = MakeText(0.085f, Color.white, TextAnchor.UpperLeft, TextAlignment.Left);
        hudBest  = MakeText(0.060f, new Color(0.8f, 0.9f, 1f), TextAnchor.UpperRight, TextAlignment.Right);
        comboText= MakeText(0.14f, new Color(1f, 0.85f, 0.4f), TextAnchor.MiddleCenter, TextAlignment.Center);
        banner   = MakeText(0.12f, Color.white, TextAnchor.MiddleCenter, TextAlignment.Center);
        hint     = MakeText(0.055f, new Color(0.85f, 0.92f, 1f), TextAnchor.MiddleCenter, TextAlignment.Center);
        dbg      = MakeText(0.040f, new Color(0.7f, 1f, 0.8f), TextAnchor.LowerLeft, TextAlignment.Left);
        dbg.gameObject.SetActive(false);

        // full-screen golden FEVER tint (behind text)
        var tq = GameObject.CreatePrimitive(PrimitiveType.Quad);
        NoCollide(tq);
        var fsh = Shader.Find("Sprites/Default"); if (fsh == null) fsh = Shader.Find("Universal Render Pipeline/Lit");
        tq.GetComponent<Renderer>().sharedMaterial = new Material(fsh) { color = new Color(1f, 0.7f, 0.2f, 0f) };
        tq.transform.SetParent(cam, false);
        tq.transform.localPosition = new Vector3(0f, 0f, HUD_Z + 1.5f);
        tq.transform.localScale = new Vector3(90f, 60f, 1f);
        feverTint = tq.transform;

        comboText.text = ""; banner.text = "";
        AdjustHud();
    }

    void AdjustHud()
    {
        if (camComp == null) return;
        float aspect = Mathf.Max(0.35f, camComp.aspect);
        halfH = HUD_Z * Mathf.Tan(camComp.fieldOfView * 0.5f * Mathf.Deg2Rad);
        halfW = halfH * aspect;
        const float REF = 6.6f;
        hudScale = Mathf.Clamp(halfW / REF, 0.4f, 1.2f);
        bool portrait = aspect < 0.95f;
        float ix = halfW * (portrait ? 0.98f : 0.94f), topY0 = halfH * 0.9f;

        hudScore.transform.localPosition = new Vector3(-ix, topY0, HUD_Z); hudScore.characterSize = (portrait ? 0.05f  : 0.082f) * hudScale;
        hudBest.transform.localPosition  = new Vector3( ix, topY0, HUD_Z); hudBest.characterSize  = (portrait ? 0.042f : 0.056f) * hudScale;
        dbg.transform.localPosition      = new Vector3(-ix, -halfH * 0.5f, HUD_Z); dbg.characterSize = 0.04f * hudScale;
        comboText.transform.localPosition = new Vector3(0f, -halfH * 0.34f, HUD_Z);
        float bannerY = (state == State.Over) ? halfH * 0.02f : halfH * 0.30f;
        banner.transform.localPosition   = new Vector3(0f, bannerY, HUD_Z); banner.characterSize = (portrait ? 0.088f : 0.108f) * hudScale;
        hint.transform.localPosition      = new Vector3(0f, -halfH * 0.62f, HUD_Z); hint.characterSize = (portrait ? 0.04f : 0.052f) * hudScale;
    }

    // ===================================================================== run reset
    void ResetRun()
    {
        foreach (var b in blocks) if (b) Destroy(b.gameObject); blocks.Clear();
        foreach (var c in chunks) if (c.tr) Destroy(c.tr.gameObject); chunks.Clear();
        foreach (var r in rings) if (r.tr) Destroy(r.tr.gameObject); rings.Clear();

        state = State.Playing;
        runTime = 0f; score = 0; comboP = 0; fever = false; feverFlash = 0f;
        cx = 0f; cz = 0f; sizeX = BASE; sizeZ = BASE; topY = 0f; layer = 1; axis = 0;
        slidePhase = 0f; slideDir = 1f; curOff = -RANGE;
        dropQueued = false;
        attract = true; attractTimer = 0.6f;
        overTimer = 0f;

        // base block
        PlaceBlock(cx, cz, sizeX, sizeZ, topY, HueColor(0), false);
        SpawnSlab();

        SetAlpha(feverTint, 0f);
        comboText.text = ""; banner.text = "";
        bool portraitHint = camComp != null && camComp.aspect < 0.95f;
        hint.text = portraitHint ? "TAP to drop  ·  land it flush!" : "TAP / SPACE to drop  ·  land it flush for PERFECT";
        hudScore.gameObject.SetActive(true); hudBest.gameObject.SetActive(true);
        RefreshHud();
        cam.position = CamWant();
        cam.LookAt(FocusPoint());
    }

    // create a static placed tower block; returns its transform
    Transform PlaceBlock(float px, float pz, float sx, float sz, float py, Color col, bool perfect)
    {
        var g = GameObject.CreatePrimitive(PrimitiveType.Cube);
        NoCollide(g);
        g.transform.position = new Vector3(px, py, pz);
        g.transform.localScale = new Vector3(sx, H, sz);
        g.GetComponent<Renderer>().sharedMaterial = Mat(col, 0.12f, 0.5f, perfect ? 0.75f : 0.42f);
        blocks.Add(g.transform);
        while (blocks.Count > KEEP_BLOCKS)
        {
            if (blocks[0]) Destroy(blocks[0].gameObject);
            blocks.RemoveAt(0);
        }
        return g.transform;
    }

    void SpawnSlab()
    {
        slab.gameObject.SetActive(true);
        slab.localScale = new Vector3(sizeX, H, sizeZ);
        slabMat = Mat(HueColor(layer), 0.1f, 0.55f, 0.55f);
        slab.GetComponent<Renderer>().sharedMaterial = slabMat;
        slidePhase = 0f; slideDir = 1f; curOff = -RANGE;
        PositionSlab();
    }

    float SlideSpeed() { return Mathf.Min(SPD_MAX, SPD_BASE + (layer - 1) * 0.085f); }
    float SwayAmp()    { return Mathf.Min(0.9f, Mathf.Max(0f, (layer - 14)) * 0.045f); }   // wind kicks in high up

    void PositionSlab()
    {
        float sway = Mathf.Sin(runTime * 1.35f) * SwayAmp();
        float sy = topY + H;
        if (axis == 0) slab.position = new Vector3(cx + curOff + sway, sy, cz);
        else           slab.position = new Vector3(cx, sy, cz + curOff + sway);
    }

    // ===================================================================== update
    void Update()
    {
        float dt = Mathf.Min(Time.deltaTime, MAX_DT);
        fps = Mathf.Lerp(fps, 1f / Mathf.Max(0.0001f, Time.deltaTime), 0.1f);

        if (Input.GetKeyDown(KeyCode.F1)) { showDbg = !showDbg; dbg.gameObject.SetActive(showDbg); }

        ReadInput();

        if (state == State.Playing) UpdatePlaying(dt);
        else UpdateOver();

        UpdateChunks(dt);
        UpdateRings(dt);
        UpdateCamera(dt);
        UpdateFx(dt);
        ptrWasDown = ptrDown;
    }

    void ReadInput()
    {
        ptrDown = Input.GetMouseButton(0) || (Input.touchCount > 0 &&
                  Input.GetTouch(0).phase != TouchPhase.Ended && Input.GetTouch(0).phase != TouchPhase.Canceled);
        bool tap = (ptrDown && !ptrWasDown)
                 || Input.GetKeyDown(KeyCode.Space) || Input.GetKeyDown(KeyCode.UpArrow)
                 || Input.GetKeyDown(KeyCode.W) || Input.GetKeyDown(KeyCode.Return);
        if (tap) { dropQueued = true; attract = false; }   // any human tap takes over from the demo
    }

    void UpdatePlaying(float dt)
    {
        runTime += dt;

        // slide the slab (constant-speed ping-pong along the active axis)
        slidePhase += SlideSpeed() * dt * slideDir;
        if (slidePhase > RANGE)  { slidePhase = RANGE;  slideDir = -1f; }
        if (slidePhase < -RANGE) { slidePhase = -RANGE; slideDir = 1f; }
        curOff = slidePhase;
        PositionSlab();

        bool drop = dropQueued;
        if (attract) drop = AttractWantsDrop();
        dropQueued = false;

        if (drop) DoDrop();

        if (runTime > 5f && state == State.Playing) hint.text = "";
        RefreshHud();
    }

    // ---------------------------------------------------------------- the one action
    void DoDrop()
    {
        float sway = Mathf.Sin(runTime * 1.35f) * SwayAmp();
        float prevC = axis == 0 ? cx : cz;
        float size  = axis == 0 ? sizeX : sizeZ;
        float perp  = axis == 0 ? cz : cx;
        float perpS = axis == 0 ? sizeZ : sizeX;
        float slabC = prevC + curOff + sway;
        float delta = slabC - prevC;
        float ad = Mathf.Abs(delta);
        float sy = topY + H;

        // total miss — nothing to land on: the whole slab tumbles and the run ends
        if (ad >= size)
        {
            slab.gameObject.SetActive(false);
            SpawnChunk(slabC, sy, perp, size, perpS, HueColor(layer), new Vector3(Mathf.Sign(delta) * 3.5f, 1.5f, 0f));
            GameOver();
            return;
        }

        bool perfect = ad < PERFECT_EPS;
        float newC, newSize;
        Color col = HueColor(layer);

        if (perfect)
        {
            newC = prevC;
            newSize = Mathf.Min(BASE, size + GROW);
            comboP++;
            int mult = fever ? 2 : 1;
            score += 25 * mult;
            SpawnRing(sy, Mathf.Max(sizeX, sizeZ) * 0.5f, col);
            // rising pentatonic chime with the streak
            int[] pent = { 0, 2, 4, 7, 9, 12, 14, 16, 19, 21, 24 };
            float semis = pent[Mathf.Min(comboP - 1, pent.Length - 1)];
            Juice.Blip(523.25f * Mathf.Pow(2f, semis / 12f), 0.10f, 0.42f);
            Juice.Score(slab.position);
            Juice.Shake(0.14f);
            feverFlash = 1f;
            if (comboP >= 6 && !fever) { fever = true; banner.text = "FEVER  x2"; bannerTimer = 1.1f; Juice.Blip(880f, 0.12f, 0.35f); }
        }
        else
        {
            float overlap = size - ad;
            newSize = overlap;
            newC = prevC + delta * 0.5f;
            // sliced overhang chunk on the leading side
            float chunkC = slabC + Mathf.Sign(delta) * newSize * 0.5f;
            SpawnChunk(chunkC, sy, perp, ad, perpS, col, new Vector3(Mathf.Sign(delta) * 2.4f, 0.4f, 0f), axis);
            comboP = 0;
            if (fever) { fever = false; }
            score += 10;
            Juice.Blip(150f, 0.14f, 0.4f);        // low thunk
            Juice.Pop(new Vector3(chunkC, sy, perp), col, 6);
            Juice.Shake(0.09f);
        }

        // commit the new top
        if (axis == 0) { cx = newC; sizeX = newSize; }
        else           { cz = newC; sizeZ = newSize; }
        topY += H;
        layer++;
        PlaceBlock(cx, cz, sizeX, sizeZ, topY, col, perfect);

        axis ^= 1;
        SpawnSlab();

        if (score > best) { best = score; PlayerPrefs.SetInt("skystack_best", best); PlayerPrefs.Save(); }
        RefreshHud();

        // keep the idle demo fresh: bail after a tall run so it starts over cleanly
        if (attract && layer > 140) ResetRun();
    }

    // ---------------------------------------------------------------- sliced chunks (pure transform physics)
    void SpawnChunk(float px, float py, float perp, float alongSize, float perpSize, Color col, Vector3 vel, int alongAxis = 0)
    {
        var g = GameObject.CreatePrimitive(PrimitiveType.Cube);
        NoCollide(g);
        Vector3 scl = alongAxis == 0 ? new Vector3(alongSize, H, perpSize) : new Vector3(perpSize, H, alongSize);
        Vector3 pos = alongAxis == 0 ? new Vector3(px, py, perp) : new Vector3(perp, py, px);
        g.transform.localScale = scl;
        g.transform.position = pos;
        var mat = Mat(col, 0.12f, 0.5f, 0.42f);
        g.GetComponent<Renderer>().sharedMaterial = mat;
        chunks.Add(new Chunk {
            tr = g.transform, vel = vel, life = 2.6f, mat = mat, col = col,
            spin = new Vector3(Random.Range(-1f, 1f), Random.Range(-1f, 1f), Random.Range(-1f, 1f)) * Random.Range(120f, 320f)
        });
    }

    void UpdateChunks(float dt)
    {
        for (int i = chunks.Count - 1; i >= 0; i--)
        {
            var c = chunks[i];
            c.vel.y -= 22f * dt;                       // gravity
            c.tr.position += c.vel * dt;
            c.tr.Rotate(c.spin * dt, Space.Self);
            c.life -= dt;
            if (c.life < 0.7f)                          // fade the last stretch
            {
                var col = c.col; col.a = Mathf.Clamp01(c.life / 0.7f);
                if (c.mat.HasProperty("_BaseColor")) c.mat.SetColor("_BaseColor", col);
                if (c.mat.HasProperty("_Color")) c.mat.SetColor("_Color", col);
            }
            if (c.life <= 0f || c.tr.position.y < topY - 60f)
            {
                if (c.tr) Destroy(c.tr.gameObject);
                chunks.RemoveAt(i);
            }
        }
    }

    // ---------------------------------------------------------------- perfect shock rings
    void SpawnRing(float y, float startR, Color col)
    {
        var g = new GameObject("Ring");
        g.AddComponent<MeshFilter>().sharedMesh = RingMesh(0.86f, 1f, 48);
        var mr = g.AddComponent<MeshRenderer>();
        var mat = MatUnlit(new Color(col.r, col.g, col.b, 0.9f));
        mr.sharedMaterial = mat;
        g.transform.position = new Vector3(cx, y + H * 0.5f + 0.02f, cz);
        rings.Add(new Ring { tr = g.transform, r = startR, maxR = startR + 2.6f, life = 0.5f, maxLife = 0.5f, mat = mat, col = col });
    }

    void UpdateRings(float dt)
    {
        for (int i = rings.Count - 1; i >= 0; i--)
        {
            var r = rings[i];
            float k = 1f - r.life / r.maxLife;
            float rr = Mathf.Lerp(r.r, r.maxR, k);
            r.tr.localScale = new Vector3(rr, 1f, rr);
            r.life -= dt;
            var col = r.col; col.a = Mathf.Clamp01(r.life / r.maxLife) * 0.9f;
            r.mat.color = col;
            if (r.mat.HasProperty("_BaseColor")) r.mat.SetColor("_BaseColor", col);
            if (r.life <= 0f) { if (r.tr) Destroy(r.tr.gameObject); rings.RemoveAt(i); }
        }
    }

    // ---------------------------------------------------------------- game over
    void GameOver()
    {
        state = State.Over;
        fever = false;
        if (score > best) { best = score; PlayerPrefs.SetInt("skystack_best", best); PlayerPrefs.Save(); }
        Juice.Lose(); Juice.Shake(0.4f);
        hint.text = "";
        hudScore.gameObject.SetActive(false); hudBest.gameObject.SetActive(false);   // card shows these; avoid header overlap
        bool portrait = camComp != null && camComp.aspect < 0.95f;
        string tail = portrait ? "\n\nTAP to rebuild" : "\n\nTAP / R  to rebuild";
        banner.text = "MISSED!\nHEIGHT  " + (layer - 1) + "\nSCORE  " + score + "\nBEST  " + best + tail;
        bannerTimer = 999f;
        overTimer = 2.8f;
    }

    void UpdateOver()
    {
        if (Input.GetKeyDown(KeyCode.R) || Input.GetKeyDown(KeyCode.Space) || (ptrDown && !ptrWasDown))
            ResetRun();
        else if (attract) { overTimer -= Time.deltaTime; if (overTimer <= 0f) ResetRun(); }
        dropQueued = false;
    }

    // ---------------------------------------------------------------- idle demo autopilot
    bool AttractWantsDrop()
    {
        // aim for a near-perfect stack: fire as the slab crosses the centre, moving toward it.
        // a hair of tolerance means it occasionally slices (shows the mechanic) but mostly climbs.
        float sway = Mathf.Sin(runTime * 1.35f) * SwayAmp();
        float off = curOff + sway;
        // predict a touch ahead so we don't always overshoot at high speed
        float lead = SlideSpeed() * 0.016f * slideDir;
        float pred = off + lead;
        return Mathf.Abs(pred) < 0.12f;
    }

    // ---------------------------------------------------------------- camera
    Vector3 FocusPoint() { return new Vector3(0f, topY - 1.2f, 0f); }

    Vector3 CamWant()
    {
        float aspect = Mathf.Max(0.35f, camComp != null ? camComp.aspect : 1.6f);
        float zoom = Mathf.Clamp(1.5f / aspect, 1f, 1.9f);
        Vector3 off = new Vector3(8.4f, 7.0f, -10.6f) * zoom;
        return FocusPoint() + off;
    }

    void UpdateCamera(float dt)
    {
        if (camComp == null) return;
        AdjustHud();
        Vector3 want = CamWant();
        cam.position = Vector3.SmoothDamp(cam.position, want, ref camVel, 0.16f);
        // aim at the focus, then add a tiny decaying shake
        Quaternion look = Quaternion.LookRotation(FocusPoint() - cam.position, Vector3.up);
        cam.rotation = look;
        if (shakeT > 0.001f)
        {
            shakeT = Mathf.Lerp(shakeT, 0f, dt * 9f);
            cam.rotation = look * Quaternion.Euler(Random.insideUnitSphere * shakeT * 2.2f);
        }
    }

    // ---------------------------------------------------------------- fx + hud
    void UpdateFx(float dt)
    {
        if (feverFlash > 0f) feverFlash = Mathf.Max(0f, feverFlash - dt * 2.6f);

        // slab breathing glow
        if (slabMat != null && slab.gameObject.activeSelf)
        {
            float pulse = 0.55f + Mathf.Sin(Time.time * 6f) * 0.12f;
            if (slabMat.HasProperty("_EmissionColor"))
                slabMat.SetColor("_EmissionColor", HueColor(layer) * pulse);
        }

        // fever golden tint (breathing) — kept subtle so the neon tower stays readable
        float targetA = (fever && state == State.Playing) ? 0.10f + Mathf.Sin(Time.time * 8f) * 0.03f : 0f;
        var fr = feverTint.GetComponent<Renderer>();
        float curA = fr.sharedMaterial.color.a;
        SetAlpha(feverTint, Mathf.MoveTowards(curA, targetA, dt * 1.2f));

        // combo readout
        if (comboP >= 2 && state == State.Playing)
        {
            bool portrait = camComp != null && camComp.aspect < 0.95f;
            if (fever) comboText.text = portrait ? "FEVER x2" : ("FEVER x2  ·  PERFECT x" + comboP);
            else       comboText.text = "PERFECT x" + comboP;
            comboText.color = fever ? new Color(1f, 0.8f, 0.3f) : new Color(0.7f, 1f, 0.9f);
            comboText.characterSize = ((portrait ? 0.052f : 0.085f) + feverFlash * 0.03f) * hudScale;
        }
        else comboText.text = "";

        if (bannerTimer > 0f && state == State.Playing)
        {
            bannerTimer -= dt;
            if (bannerTimer <= 0f) banner.text = "";
        }

        if (showDbg)
            dbg.text = string.Format(
                "fps {0:00}  state {1}  layer {2}  axis {3}\nfoot {4:0.00} x {5:0.00}   off {6:0.00}  spd {7:0.0}  sway {8:0.00}\nscore {9}  perfectC {10}  fever {11}  attract {12}\nblocks {13}  chunks {14}  rings {15}",
                fps, state, layer, axis == 0 ? "X" : "Z",
                sizeX, sizeZ, curOff, SlideSpeed(), SwayAmp(),
                score, comboP, fever, attract, blocks.Count, chunks.Count, rings.Count);

        // route Juice camera shake into our LookRotation-based shake
        // (Juice shakes localPosition; here we add rotational shake via shakeT on big events)
    }

    void RefreshHud()
    {
        if (hudScore) hudScore.text = "SCORE  " + score + "\nHEIGHT " + (layer - 1);
        if (hudBest) hudBest.text = "BEST\n" + best;
    }

    void SetAlpha(Transform t, float a)
    {
        var r = t.GetComponent<Renderer>();
        if (r == null) return;
        var c = r.sharedMaterial.color; c.a = a; r.sharedMaterial.color = c;
    }
}
