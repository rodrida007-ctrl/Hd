using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using UnityEngine;

// Блок 8: сеть по TCP через Radmin VPN.
// Хост ведёт всю игру (враги, урон, прокачка). Клиент шлёт ввод и получает снимок мира.
// Меню: одиночная игра, создать игру (хост), подключиться по IP.
// Управление: WASD, мышь, ЛКМ - атака, Q/E/R - способности, 1-9 или колесо - стихия.

public enum NetMode { Single, Host, Client }

public static class GameBootstrap
{
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Boot()
    {
        if (Object.FindFirstObjectByType<GameCore>() != null) return;
        new GameObject("Game").AddComponent<GameCore>();
    }
}

public class PlayerState
{
    public Transform t;
    public Renderer r;
    public Element el = Element.Fire;
    public float hp;
    public float[] cd = new float[9]; // 0 атака, 1..8 = Q,E,R,F,T,G,C,X
    public float punch;
    public Vector3 aim;
    public Vector3 moveDir;
    public bool attackHeld;
    public bool isRemote;
    public bool Alive => hp > 0f;
}

public class GameCore : MonoBehaviour
{
    public float arenaRadius = 14f;
    public float playerSpeed = 7f;
    public float playerMaxHp = 100f;
    public int Port = 7777;

    // Выбор режима из меню
    public static NetMode Mode = NetMode.Single;
    public static string HostIp = "26.0.0.1";

    const float BaseAttackCd = 0.35f;
    const float BaseQCd = 6f, BaseECd = 8f, BaseRCd = 12f;

    bool started;
    bool gameOver;
    string statusText = "";
    string ipField = "26.0.0.1";

    int wave = 1, score, level = 1, xp, xpToNext = 30, pendingLevels;
    bool choosing;
    int[] options = new int[4];
    float damageMul = 1f, attackCdMul = 1f, cdMul = 1f;
    float spawnTimer, snapTimer, inputTimer;
    int nextEnemyId = 1;
    Vector3 lastSentAim;
    bool lastSentAttack;

    static readonly string[] UpgradeNames =
    {
        "Урон +20%", "Скорость атаки +20%", "Откаты способностей -15%", "Здоровье +30 и лечение"
    };
    static readonly string[] UpgradeDesc =
    {
        "Весь урон растёт.", "Атака ЛКМ срабатывает чаще.",
        "Q, E, R восстанавливаются быстрее.", "Больше максимального HP, полное лечение."
    };

    PlayerState local, remote;
    readonly List<PlayerState> players = new List<PlayerState>();
    Camera cam;
    Renderer floorRenderer;
    Vector3 aimPoint;
    readonly List<Enemy> enemies = new List<Enemy>();

    // Сеть
    TcpListener listener;
    NetLink link;
    readonly Dictionary<int, Transform> enemyViews = new Dictionary<int, Transform>();
    readonly List<string> pendingSnap = new List<string>();

    static float F(string s) => float.Parse(s, CultureInfo.InvariantCulture);

    // Перебиндинг: 0 - атака, 1..8 - Q,E,R,F,T,G,C,X
    static readonly KeyCode[] DefaultBinds =
    {
        KeyCode.Mouse0, KeyCode.Q, KeyCode.E, KeyCode.R, KeyCode.F, KeyCode.T, KeyCode.G, KeyCode.C, KeyCode.X
    };
    KeyCode[] binds = (KeyCode[])DefaultBinds.Clone();
    int rebindSlot = -1;
    bool showBinds;

    // Телефон: включается автоматически. forceTouch - проверка сенсора на ПК (галочка в Inspector)
    public bool forceTouch;
    readonly TouchControls touch = new TouchControls();
    bool Mobile => Application.isMobilePlatform || forceTouch;

    void LoadBinds()
    {
        for (int i = 0; i < binds.Length; i++)
            if (PlayerPrefs.HasKey("bind" + i)) binds[i] = (KeyCode)PlayerPrefs.GetInt("bind" + i);
    }

    void ResetBinds()
    {
        for (int i = 0; i < binds.Length; i++) { binds[i] = DefaultBinds[i]; PlayerPrefs.DeleteKey("bind" + i); }
        PlayerPrefs.Save();
    }

    void UpdateRebind()
    {
        if (rebindSlot < 0 && Input.GetKeyDown(KeyCode.B)) showBinds = !showBinds;
        if (rebindSlot < 0 || !Input.anyKeyDown) return;
        if (Input.GetKeyDown(KeyCode.Escape)) { rebindSlot = -1; return; }
        foreach (KeyCode k in System.Enum.GetValues(typeof(KeyCode)))
        {
            if (k == KeyCode.None || k == KeyCode.Mouse0 || k == KeyCode.Mouse1 || k == KeyCode.Escape) continue;
            if (!Input.GetKeyDown(k)) continue;
            binds[rebindSlot] = k;
            PlayerPrefs.SetInt("bind" + rebindSlot, (int)k);
            PlayerPrefs.Save();
            rebindSlot = -1;
            return;
        }
    }

    static string KeyName(KeyCode k) => k == KeyCode.Mouse0 ? "ЛКМ" : k.ToString();
    static string FormatCd(float c) => c > 0f ? "(" + c.ToString("F1", CultureInfo.InvariantCulture) + "с)" : "";

    void DrawBinds()
    {
        float w = 460, h = 440, x = Screen.width - w - 20, y = 60;
        GUI.Box(new Rect(x, y, w, h), "Управление (B - закрыть)");
        for (int i = 0; i < binds.Length; i++)
        {
            string name = i == 0 ? "Атака" : "Способность " + SkillData.KeyNames[i - 1];
            GUI.Label(new Rect(x + 20, y + 40 + i * 36, 200, 24), name);
            string btn = rebindSlot == i ? "нажмите клавишу..." : KeyName(binds[i]);
            if (GUI.Button(new Rect(x + 230, y + 38 + i * 36, 200, 28), btn)) rebindSlot = i;
        }
        if (GUI.Button(new Rect(x + 20, y + h - 50, w - 40, 32), "Сбросить на стандартные")) ResetBinds();
    }

    string SkillLine(int idx)
    {
        var sb = new StringBuilder();
        sb.Append($"[{KeyName(binds[0])}] атака ").Append(FormatCd(local.cd[0]));
        for (int s = 1; s <= 8; s++)
            sb.Append($"   [{KeyName(binds[s])}] {SkillData.Names[s - 1][idx]} ").Append(FormatCd(local.cd[s]));
        return sb.ToString();
    }

    static string S(float v) => v.ToString("F2", CultureInfo.InvariantCulture);

    void Start()
    {
        LoadBinds();
        if (Mobile)
        {
            Screen.orientation = ScreenOrientation.LandscapeLeft;
            Screen.autorotateToPortrait = false;
            Screen.autorotateToPortraitUpsideDown = false;
        }
        cam = Camera.main;
        if (cam == null)
        {
            var camGo = new GameObject("Main Camera");
            camGo.tag = "MainCamera";
            cam = camGo.AddComponent<Camera>();
        }
        cam.clearFlags = CameraClearFlags.SolidColor;
        cam.backgroundColor = new Color(0.05f, 0.05f, 0.08f);
        cam.transform.position = new Vector3(0, 18, -12);
        cam.transform.LookAt(Vector3.zero);

        if (FindFirstObjectByType<Light>() == null)
        {
            var lightGo = new GameObject("Sun");
            var light = lightGo.AddComponent<Light>();
            light.type = LightType.Directional;
            lightGo.transform.rotation = Quaternion.Euler(50, -30, 0);
        }

        var floor = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
        floor.name = "Arena";
        floor.transform.position = new Vector3(0, -0.025f, 0);
        floor.transform.localScale = new Vector3(arenaRadius * 2f, 0.05f, arenaRadius * 2f);
        floorRenderer = floor.GetComponent<Renderer>();
        ThemeArena();
    }

    void StartGame(NetMode mode)
    {
        Mode = mode;
        statusText = "";
        if (mode == NetMode.Host)
        {
            try
            {
                listener = new TcpListener(IPAddress.Any, Port);
                listener.Start();
                statusText = $"Ждём игрока на порту {Port}. Адрес для друга: твой IP из Radmin.";
            }
            catch (System.Exception ex) { statusText = "Не удалось открыть порт: " + ex.Message; return; }
        }
        else if (mode == NetMode.Client)
        {
            HostIp = ipField.Trim();
            try
            {
                var c = new TcpClient();
                c.Connect(HostIp, Port);
                link = new NetLink();
                link.Attach(c);
                link.Send("I");
                statusText = "Подключено к " + HostIp;
            }
            catch (System.Exception ex) { statusText = "Не удалось подключиться: " + ex.Message; return; }
        }

        local = NewPlayer(new Vector3(0, 1, 0), false);
        SetPlayerElement(local, 0);
        local.hp = playerMaxHp;
        if (mode == NetMode.Client)
        {
            remote = NewPlayer(new Vector3(-2, 1, 0), true);
            remote.hp = playerMaxHp;
        }
        started = true;
    }

    PlayerState NewPlayer(Vector3 pos, bool isRemote)
    {
        var go = GameObject.CreatePrimitive(PrimitiveType.Capsule);
        go.name = isRemote ? "Remote" : "Player";
        go.transform.position = pos;
        var ps = new PlayerState { t = go.transform, r = go.GetComponent<Renderer>(), isRemote = isRemote };
        players.Add(ps);
        return ps;
    }

    void RemoveRemote()
    {
        if (remote == null) return;
        players.Remove(remote);
        Destroy(remote.t.gameObject);
        remote = null;
    }

    void Update()
    {
        UpdateRebind();
        if (!started) return;
        if (Mode == NetMode.Client) { ClientUpdate(); return; }
        HostUpdate();
    }

    // ───────── ХОСТ ─────────
    void HostUpdate()
    {
        PollListener();
        PollHostInbox();

        if (gameOver) { SendSnapshot(); return; }

        if (choosing)
        {
            if (Input.GetKeyDown(KeyCode.Alpha1)) PickUpgrade(0);
            if (Input.GetKeyDown(KeyCode.Alpha2)) PickUpgrade(1);
            if (Input.GetKeyDown(KeyCode.Alpha3)) PickUpgrade(2);
            if (Input.GetKeyDown(KeyCode.Alpha4)) PickUpgrade(3);
            SendSnapshot();
            return;
        }

        ReadLocalInput();
        foreach (var p in players)
        {
            if (p == null || !p.Alive) continue;
            for (int i = 0; i < p.cd.Length; i++) if (p.cd[i] > 0f) p.cd[i] -= Time.deltaTime;
            p.punch = Mathf.Max(0f, p.punch - Time.deltaTime * 5f);
            p.t.localScale = Vector3.one * (1f + p.punch * 0.25f);
            MovePlayer(p, p.moveDir);
            if (p.attackHeld) Attack(p);
        }

        if (local.Alive)
        {
            for (int s = 1; s <= 8; s++)
                if (Input.GetKeyDown(binds[s])) Cast(local, s);
        }

        spawnTimer -= Time.deltaTime;
        if (spawnTimer <= 0f)
        {
            SpawnEnemy();
            spawnTimer = Mathf.Max(0.5f, 2f - wave * 0.1f);
        }

        for (int i = enemies.Count - 1; i >= 0; i--)
        {
            var e = enemies[i];
            if (e == null || e.dead) { enemies.RemoveAt(i); continue; }
            var target = Nearest(e.transform.position);
            if (target == null) break;
            e.Tick(target.t.position, Time.deltaTime);
            if (e == null || e.dead) continue;
            if (Vector3.Distance(e.transform.position, target.t.position) < 1.2f)
                target.hp -= 12f * Time.deltaTime;
        }
        foreach (var p in players) if (p != null && p.Alive == false && p.r != null) p.r.enabled = false;

        if (score >= wave * 8)
        {
            wave++;
            ThemeArena();
            if (wave % 5 == 0) SpawnBoss();
        }

        if (!AnyAlive()) gameOver = true;
        SendSnapshotThrottled();
    }

    void ReadLocalInput()
    {
        if (Mobile)
        {
            touch.Update(Screen.width, Screen.height);
            local.moveDir = touch.Dir3;
            if (touch.hasAim) local.aim = AimFromScreen(touch.aimScreen);
            else local.aim = local.t.position + local.t.forward * 5f;
            local.attackHeld = touch.attack;
            if (local.Alive) foreach (int c in touch.casts) Cast(local, c);
            if (touch.nextElement) ChangeLocalElement(((int)local.el + 1) % ElementData.Names.Length);
            return;
        }

        Vector3 dir = new Vector3(Input.GetAxisRaw("Horizontal"), 0, Input.GetAxisRaw("Vertical"));
        local.moveDir = dir.sqrMagnitude > 1f ? dir.normalized : dir;
        local.aim = AimFromMouse(local);
        local.attackHeld = Input.GetKey(binds[0]);
        HandleElementInput(local, true);
    }

    void PollListener()
    {
        if (listener == null || link != null || !listener.Pending()) return;
        link = new NetLink();
        link.Attach(listener.AcceptTcpClient());
        statusText = "Игрок подключён";
    }

    void PollHostInbox()
    {
        if (link == null) return;
        while (link.Inbox.TryDequeue(out string msg))
        {
            var p = msg.Split(' ');
            switch (p[0])
            {
                case "I":
                    if (remote == null) remote = NewPlayer(new Vector3(-2, 1, 0), true);
                    remote.hp = playerMaxHp;
                    break;
                case "M":
                    if (remote == null) break;
                    remote.moveDir = new Vector3(F(p[1]), 0, F(p[2]));
                    remote.aim = new Vector3(F(p[3]), 0, F(p[4]));
                    break;
                case "A":
                    if (remote != null) remote.attackHeld = p[1] == "1";
                    break;
                case "C":
                    if (remote != null && remote.Alive) Cast(remote, int.Parse(p[1]));
                    break;
                case "E":
                    if (remote != null) SetPlayerElement(remote, int.Parse(p[1]));
                    break;
                case "#closed":
                    RemoveRemote();
                    link.Close();
                    link = null;
                    statusText = "Игрок отключился";
                    break;
            }
        }
    }

    void SendSnapshotThrottled()
    {
        snapTimer -= Time.deltaTime;
        if (snapTimer > 0f) return;
        snapTimer = 0.05f;
        SendSnapshot();
    }

    void SendSnapshot()
    {
        if (link == null || !link.Alive) return;
        link.Send($"W {wave} {score} {level} {xp} {xpToNext}");
        link.Send($"H {S(local.t.position.x)} {S(local.t.position.z)} {S(local.hp)} {(int)local.el}");
        if (remote != null)
            link.Send($"Y {S(remote.t.position.x)} {S(remote.t.position.z)} {S(remote.hp)} {(int)remote.el}");
        foreach (var e in enemies)
        {
            if (e == null || e.dead) continue;
            var pos = e.transform.position;
            link.Send($"N {e.Id} {S(pos.x)} {S(pos.z)} {(int)e.Kind} {(e.boss ? 1 : 0)} {S(e.HpFraction)}");
        }
        link.Send(gameOver ? "G 1" : "G 0");
        link.Send("Z");
    }

    // ───────── КЛИЕНТ ─────────
    void ClientUpdate()
    {
        ProcessClientInbox();
        if (link == null || !link.Alive) return;

        Vector3 dir; Vector3 aim; bool attack;
        if (Mobile)
        {
            touch.Update(Screen.width, Screen.height);
            dir = touch.Dir3;
            aim = touch.hasAim ? AimFromScreen(touch.aimScreen) : local.t.position + local.t.forward * 5f;
            attack = touch.attack;
            foreach (int c in touch.casts) link.Send("C " + c);
            if (touch.nextElement) ChangeLocalElement(((int)local.el + 1) % ElementData.Names.Length);
        }
        else
        {
            dir = new Vector3(Input.GetAxisRaw("Horizontal"), 0, Input.GetAxisRaw("Vertical"));
            if (dir.sqrMagnitude > 1f) dir.Normalize();
            aim = AimFromMouse(local);
            attack = Input.GetKey(binds[0]);
            for (int s = 1; s <= 8; s++)
                if (Input.GetKeyDown(binds[s])) link.Send("C " + s);
            HandleElementInput(local, false);
        }

        inputTimer -= Time.deltaTime;
        if (inputTimer <= 0f)
        {
            inputTimer = 1f / 30f;
            link.Send($"M {S(dir.x)} {S(dir.z)} {S(aim.x)} {S(aim.z)}");
        }
        if (attack != lastSentAttack) { link.Send(attack ? "A 1" : "A 0"); lastSentAttack = attack; }
    }

    void ProcessClientInbox()
    {
        if (link == null) return;
        while (link.Inbox.TryDequeue(out string msg))
        {
            if (msg == "#closed") { statusText = "Связь с хостом потеряна"; link = null; return; }
            if (msg == "Z") { ApplySnapshot(); pendingSnap.Clear(); continue; }
            pendingSnap.Add(msg);
        }
    }

    readonly HashSet<int> seenIds = new HashSet<int>();
    int snapWave, snapScore, snapLevel, snapXp, snapXpToNext;
    bool snapGameOver;

    void ApplySnapshot()
    {
        seenIds.Clear();
        foreach (var line in pendingSnap)
        {
            var p = line.Split(' ');
            switch (p[0])
            {
                case "W":
                    snapWave = int.Parse(p[1]); snapScore = int.Parse(p[2]); snapLevel = int.Parse(p[3]);
                    snapXp = int.Parse(p[4]); snapXpToNext = int.Parse(p[5]);
                    break;
                case "H": // хост - это для клиента "удалённый" игрок
                    if (remote != null) ApplyPlayerLine(remote, p);
                    break;
                case "Y": // клиент - это его собственный персонаж
                    ApplyPlayerLine(local, p);
                    break;
                case "N":
                    ApplyEnemyLine(p);
                    break;
                case "G":
                    snapGameOver = p[1] == "1";
                    break;
            }
        }
        // Удаляем врагов, которых больше нет в снимке
        var gone = new List<int>();
        foreach (var kv in enemyViews) if (!seenIds.Contains(kv.Key)) gone.Add(kv.Key);
        foreach (var id in gone) { Destroy(enemyViews[id].gameObject); enemyViews.Remove(id); }
    }

    void ApplyPlayerLine(PlayerState ps, string[] p)
    {
        Vector3 target = new Vector3(F(p[1]), 1f, F(p[2]));
        ps.t.position = target;
        ps.hp = F(p[3]);
        SetPlayerElement(ps, int.Parse(p[4]));
        ps.r.enabled = ps.hp > 0f;
    }

    void ApplyEnemyLine(string[] p)
    {
        int id = int.Parse(p[1]);
        seenIds.Add(id);
        if (!enemyViews.TryGetValue(id, out Transform t))
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = "EnemyView";
            Destroy(go.GetComponent<Collider>());
            t = go.transform;
            enemyViews[id] = t;
        }
        bool boss = p[5] == "1";
        float size = boss ? 2.8f : 1.1f;
        t.localScale = Vector3.one * size;
        t.position = new Vector3(F(p[2]), boss ? 1.4f : 0.7f, F(p[3]));
        t.GetComponent<Renderer>().material.color = ElementData.Colors[int.Parse(p[4])];
    }

    // ───────── ОБЩЕЕ ─────────
    void MovePlayer(PlayerState p, Vector3 dir)
    {
        if (dir.sqrMagnitude > 1f) dir.Normalize();
        Vector3 next = p.t.position + dir * playerSpeed * Time.deltaTime;
        next.y = 1f;
        if (new Vector2(next.x, next.z).magnitude > arenaRadius)
            next = new Vector3(next.x, 1f, next.z).normalized * arenaRadius;
        p.t.position = next;
        Vector3 look = p.aim - p.t.position; look.y = 0;
        if (look.sqrMagnitude > 0.01f) p.t.rotation = Quaternion.LookRotation(look);
    }

    Vector3 AimFromScreen(Vector2 guiPos)
    {
        if (cam == null) return aimPoint;
        Ray ray = cam.ScreenPointToRay(new Vector3(guiPos.x, Screen.height - guiPos.y, 0f));
        Plane ground = new Plane(Vector3.up, Vector3.zero);
        if (ground.Raycast(ray, out float d)) aimPoint = ray.GetPoint(d);
        return aimPoint;
    }

    void DrawTouchUi()
    {
        touch.Layout(Screen.width, Screen.height);
        int idx = (int)local.el;
        GUI.Box(touch.stick, "Ход");
        for (int s = 0; s < 8; s++)
        {
            string label = $"{SkillData.KeyNames[s]}\n{SkillData.Names[s][idx]}";
            string cdText = local.cd[s + 1] > 0f ? "\n" + local.cd[s + 1].ToString("F1", CultureInfo.InvariantCulture) + "с" : "";
            GUI.Box(touch.abilityRects[s], label + cdText);
        }
        GUI.Box(touch.elementRect, "Стихия: " + ElementData.Names[idx]);
    }

    Vector3 AimFromMouse(PlayerState p)
    {
        if (cam == null) return p.t.position + p.t.forward;
        Ray ray = cam.ScreenPointToRay(Input.mousePosition);
        Plane ground = new Plane(Vector3.up, Vector3.zero);
        if (ground.Raycast(ray, out float d)) aimPoint = ray.GetPoint(d);
        return aimPoint;
    }

    void HandleElementInput(PlayerState p, bool isHost)
    {
        KeyCode[] keys =
        {
            KeyCode.Alpha1, KeyCode.Alpha2, KeyCode.Alpha3, KeyCode.Alpha4, KeyCode.Alpha5,
            KeyCode.Alpha6, KeyCode.Alpha7, KeyCode.Alpha8, KeyCode.Alpha9
        };
        for (int i = 0; i < keys.Length; i++)
            if (Input.GetKeyDown(keys[i])) ChangeLocalElement(i);

        float w = Input.mouseScrollDelta.y;
        int count = ElementData.Names.Length;
        if (w > 0.1f) ChangeLocalElement(((int)local.el + 1) % count);
        else if (w < -0.1f) ChangeLocalElement(((int)local.el + count - 1) % count);
    }

    void ChangeLocalElement(int idx)
    {
        SetPlayerElement(local, idx);
        if (Mode == NetMode.Client && link != null) link.Send($"E {idx}");
    }

    void SetPlayerElement(PlayerState p, int idx)
    {
        p.el = (Element)idx;
        p.r.material.color = ElementData.Colors[idx];
    }

    PlayerState Nearest(Vector3 pos)
    {
        PlayerState best = null; float bd = float.MaxValue;
        foreach (var p in players)
        {
            if (p == null || !p.Alive) continue;
            float d = Vector3.Distance(p.t.position, pos);
            if (d < bd) { bd = d; best = p; }
        }
        return best;
    }

    bool AnyAlive()
    {
        foreach (var p in players) if (p != null && p.Alive) return true;
        return false;
    }

    void Attack(PlayerState p)
    {
        if (p.cd[0] > 0f) return;
        p.cd[0] = BaseAttackCd * attackCdMul;
        p.punch = 0.6f;
        Vector3 origin = p.t.position + Vector3.up * 0.5f;
        Vector3 dir = p.aim - p.t.position; dir.y = 0;
        if (dir.sqrMagnitude < 0.01f) dir = p.t.forward; else dir.Normalize();
        Burst.Spawn(origin, 0.4f, ElementData.Colors[(int)p.el], 0.15f);
        SpawnProjectile(p, origin, dir * 22f, 30f);
    }

    // slot: 1..8 = Q,E,R,F,T,G,C,X. Действие берётся из таблицы SkillData.
    void Cast(PlayerState p, int slot)
    {
        if (p.cd[slot] > 0f) return;
        int idx = slot - 1;
        p.cd[slot] = SkillData.Cooldown[idx] * cdMul;
        p.punch = 1f;
        Color c = ElementData.Colors[(int)p.el];
        float r = SkillData.Radius[idx];
        float dmg = SkillData.Damage[idx];

        switch (SkillData.Kind[idx])
        {
            case 0: // по точке прицела
                Burst.Spawn(p.aim, r, c, 0.35f);
                Area(p, p.aim, r, dmg);
                break;
            case 1: // вокруг мага
                Burst.Spawn(p.t.position, r, c, 0.4f);
                Area(p, p.t.position, r, dmg);
                break;
            case 2: // лечение
                Burst.Spawn(p.t.position, 1.5f, c, 0.4f);
                p.hp = Mathf.Min(playerMaxHp, p.hp + 25f);
                break;
            case 3: // рывок к прицелу с ударом в конце
                {
                    Vector3 dir = AimDir(p);
                    Vector3 to = p.t.position + dir * 6f;
                    Vector2 v = new Vector2(to.x, to.z);
                    if (v.magnitude > arenaRadius) to = to.normalized * arenaRadius;
                    Burst.Spawn(p.t.position, 1.2f, c, 0.2f);
                    to.y = 1f;
                    p.t.position = to;
                    Burst.Spawn(to, r, c, 0.3f);
                    Area(p, to, r, dmg);
                    break;
                }
            case 4: // веер из 5 снарядов
                {
                    Vector3 dir = AimDir(p);
                    Vector3 origin = p.t.position + Vector3.up * 0.5f;
                    for (int i = -2; i <= 2; i++)
                    {
                        Vector3 d = Quaternion.AngleAxis(i * 12f, Vector3.up) * dir;
                        SpawnProjectile(p, origin, d * 22f, dmg);
                    }
                    break;
                }
        }
    }

    Vector3 AimDir(PlayerState p)
    {
        Vector3 dir = p.aim - p.t.position; dir.y = 0;
        return dir.sqrMagnitude < 0.01f ? p.t.forward : dir.normalized;
    }

    public void Hit(Enemy e, float dmg, Element el)
    {
        if (e == null || e.dead) return;
        float total = dmg * damageMul * (e.Weakness == el ? 2f : 1f);
        e.Damage(total);
        if (e == null || e.dead) return;
        StatusType s = ElementData.Status[(int)el];
        if (s == StatusType.Heal)
        {
            foreach (var p in players)
                if (p.Alive) p.hp = Mathf.Min(playerMaxHp, p.hp + 3f);
        }
        else
        {
            e.ApplyStatus(s);
        }
    }

    void Area(PlayerState p, Vector3 center, float radius, float dmg)
    {
        foreach (var e in enemies)
            if (e != null && !e.dead && Vector3.Distance(e.transform.position, center) < radius)
                Hit(e, dmg, p.el);
    }

    void SpawnProjectile(PlayerState p, Vector3 pos, Vector3 vel, float dmg)
    {
        var s = GameObject.CreatePrimitive(PrimitiveType.Sphere);
        s.transform.position = pos;
        s.transform.localScale = Vector3.one * 0.6f;
        s.GetComponent<Renderer>().material.color = ElementData.Colors[(int)p.el];
        Destroy(s.GetComponent<Collider>());
        s.AddComponent<Projectile>().Init(vel, dmg, p.el, this, enemies);
    }

    void SpawnEnemy()
    {
        float a = Random.value * Mathf.PI * 2f;
        Vector3 pos = new Vector3(Mathf.Cos(a), 0, Mathf.Sin(a)) * (arenaRadius + 1f);
        Element kind = (Element)Random.Range(0, ElementData.Names.Length);
        var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
        go.name = "Enemy";
        go.transform.position = new Vector3(pos.x, 0.7f, pos.z);
        go.transform.localScale = Vector3.one * 1.1f;
        go.GetComponent<Renderer>().material.color = ElementData.Colors[(int)kind];
        var e = go.AddComponent<Enemy>();
        e.Init(nextEnemyId++, 40f + wave * 10f, 2.5f + wave * 0.1f, this, kind, ElementData.Weakness[(int)kind]);
        enemies.Add(e);
    }

    void SpawnBoss()
    {
        float a = Random.value * Mathf.PI * 2f;
        Vector3 pos = new Vector3(Mathf.Cos(a), 0, Mathf.Sin(a)) * (arenaRadius + 2f);
        Element kind = (Element)Random.Range(0, ElementData.Names.Length);
        var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
        go.name = "Boss";
        go.transform.position = new Vector3(pos.x, 1.4f, pos.z);
        go.transform.localScale = Vector3.one * 2.8f;
        go.GetComponent<Renderer>().material.color = ElementData.Colors[(int)kind];
        var e = go.AddComponent<Enemy>();
        e.Init(nextEnemyId++, (40f + wave * 10f) * 8f, 1.6f, this, kind, ElementData.Weakness[(int)kind]);
        e.boss = true;
        enemies.Add(e);
    }

    void ThemeArena()
    {
        floorRenderer.material.color = Color.HSVToRGB((wave * 0.09f) % 1f, 0.35f, 0.22f);
    }

    public void OnEnemyKilled(int xpReward)
    {
        score += 10;
        xp += xpReward;
        while (xp >= xpToNext)
        {
            xp -= xpToNext;
            xpToNext = Mathf.RoundToInt(xpToNext * 1.25f);
            level++;
            pendingLevels++;
        }
        if (pendingLevels > 0 && !choosing) OpenUpgradeChoice();
    }

    void OpenUpgradeChoice()
    {
        choosing = true;
        for (int i = 0; i < options.Length; i++) options[i] = i;
        for (int i = options.Length - 1; i > 0; i--)
        {
            int j = Random.Range(0, i + 1);
            (options[i], options[j]) = (options[j], options[i]);
        }
    }

    void PickUpgrade(int slot)
    {
        if (!choosing) return;
        switch (options[slot])
        {
            case 0: damageMul *= 1.2f; break;
            case 1: attackCdMul *= 0.83f; break;
            case 2: cdMul *= 0.85f; break;
            case 3:
                playerMaxHp += 30f;
                foreach (var p in players) if (p != null) p.hp = playerMaxHp;
                break;
        }
        pendingLevels--;
        choosing = pendingLevels > 0;
        if (choosing) OpenUpgradeChoice();
    }

    // ───────── ИНТЕРФЕЙС ─────────
    void OnGUI()
    {
        if (!started)
        {
            float w = 420, h = 300, x = (Screen.width - w) / 2, y = (Screen.height - h) / 2;
            GUI.Box(new Rect(x, y, w, h), "Маг стихий");
            if (GUI.Button(new Rect(x + 40, y + 40, w - 80, 40), "Одиночная игра"))
                StartGame(NetMode.Single);
            if (GUI.Button(new Rect(x + 40, y + 90, w - 80, 40), "Создать игру (хост)"))
                StartGame(NetMode.Host);
            GUI.Label(new Rect(x + 40, y + 140, w - 80, 20), "IP хоста (из Radmin VPN, 26.x.x.x):");
            ipField = GUI.TextField(new Rect(x + 40, y + 162, w - 80, 26), ipField);
            if (GUI.Button(new Rect(x + 40, y + 200, w - 80, 40), "Подключиться"))
                StartGame(NetMode.Client);
            GUI.Label(new Rect(x + 40, y + 250, w - 80, 40), statusText);
            if (showBinds) DrawBinds();
            return;
        }

        int idx = (int)local.el;
        GUI.Label(new Rect(10, 10, 700, 24),
            $"HP: {Mathf.Max(0, local.hp):0}   Счёт: {score}   Волна: {wave}   Уровень: {level}   Опыт: {xp}/{xpToNext}   {statusText}");
        GUI.Label(new Rect(10, 34, 800, 24),
            $"Стихия [1-9 / колесо]: {ElementData.Names[idx]}   Эффект: {ElementData.StatusNames[(int)ElementData.Status[idx]]}");
        if (Mode == NetMode.Client)
            GUI.Label(new Rect(10, 58, 1000, 24), "Клиент: атаки и способности считаются на хосте.");
        else
            GUI.Label(new Rect(10, 58, 1000, 24), SkillLine(idx));

        if (Mode != NetMode.Client && choosing)
        {
            float w = 520, h = 330, x = (Screen.width - w) / 2, y = (Screen.height - h) / 2;
            GUI.Box(new Rect(x, y, w, h), $"Уровень {level}: выберите улучшение");
            for (int i = 0; i < 4; i++)
            {
                int up = options[i];
                if (GUI.Button(new Rect(x + 30, y + 50 + i * 68, w - 60, 56),
                    $"[{i + 1}] {UpgradeNames[up]}\n{UpgradeDesc[up]}"))
                    PickUpgrade(i);
            }
        }

        if (Mobile && started) DrawTouchUi();
        bool over = Mode == NetMode.Client ? snapGameOver : gameOver;
        if (over) GUI.Label(new Rect(10, 82, 300, 24), "Поражение. Перезапустите сцену.");
        if (showBinds) DrawBinds();
    }
}

public class Enemy : MonoBehaviour
{
    public int Id;
    public bool dead;
    public bool boss;
    public Element Kind;
    public Element Weakness;
    float hp, maxHp, speed;
    GameCore core;

    float burnT, burnDps, slowT, freezeT, poisonT, poisonDps;

    public float HpFraction => maxHp > 0f ? Mathf.Clamp01(hp / maxHp) : 0f;

    public void Init(int id, float maxHealth, float spd, GameCore c, Element kind, Element weak)
    {
        Id = id; hp = maxHealth; maxHp = maxHealth; speed = spd; core = c; Kind = kind; Weakness = weak;
    }

    public void ApplyStatus(StatusType s)
    {
        switch (s)
        {
            case StatusType.Burn: burnT = 3f; burnDps = 12f; break;
            case StatusType.Slow: slowT = 2.5f; break;
            case StatusType.Freeze: freezeT = 1.2f; break;
            case StatusType.Shock: freezeT = 0.6f; break;
            case StatusType.Poison: poisonT = 5f; poisonDps = 6f; break;
        }
    }

    public void Tick(Vector3 target, float dt)
    {
        if (dead) return;
        if (burnT > 0f) { burnT -= dt; Damage(burnDps * dt); if (dead) return; }
        if (poisonT > 0f) { poisonT -= dt; Damage(poisonDps * dt); if (dead) return; }
        if (slowT > 0f) slowT -= dt;
        if (freezeT > 0f) { freezeT -= dt; return; }

        Vector3 dir = target - transform.position; dir.y = 0;
        if (dir.sqrMagnitude > 0.0001f)
        {
            float sp = slowT > 0f ? speed * 0.4f : speed;
            transform.position += dir.normalized * sp * dt;
        }
    }

    public void Damage(float amount)
    {
        if (dead) return;
        hp -= amount;
        if (hp <= 0f)
        {
            dead = true;
            core.OnEnemyKilled(boss ? 100 : 12 + Mathf.RoundToInt(speed * 2f));
            Burst.Spawn(transform.position, 0.9f, ElementData.Colors[(int)Kind], 0.3f);
            Destroy(gameObject);
        }
    }
}

public class Projectile : MonoBehaviour
{
    Vector3 vel; float dmg; Element el; float life = 2f;
    GameCore core; List<Enemy> targets;

    public void Init(Vector3 v, float d, Element e, GameCore c, List<Enemy> t)
    {
        vel = v; dmg = d; el = e; core = c; targets = t;
    }

    void Update()
    {
        transform.position += vel * Time.deltaTime;
        life -= Time.deltaTime;
        if (life <= 0f) { Destroy(gameObject); return; }
        foreach (var e in targets)
        {
            if (e == null || e.dead) continue;
            if (Vector3.Distance(e.transform.position, transform.position) < 1f)
            {
                core.Hit(e, dmg, el);
                Destroy(gameObject);
                return;
            }
        }
    }
}
