using System.Collections.Generic;
using UnityEngine;

// Сенсорное управление для телефона (ландшафт).
// Левая часть экрана: стик движения. Правая часть: ведите пальцем, чтобы целиться, - мага атакует.
// Справа внизу: 8 кнопок способностей (Q..X). Справа вверху: смена стихии.
// Координаты: GUI (начало сверху слева).
public class TouchControls
{
    public Vector2 move;          // x вправо, y вперёд (в мир: z)
    public bool attack;
    public bool hasAim;
    public Vector2 aimScreen;
    public bool nextElement;
    public readonly List<int> casts = new List<int>(); // 1..8 = Q..X

    public Rect stick;
    public Rect[] abilityRects = new Rect[8];
    public Rect elementRect;

    Vector2 stickCenter;
    const float StickR = 110f;
    int stickId = -1, aimId = -1;

    public Vector3 Dir3 => new Vector3(move.x, 0f, move.y);

    public void Layout(float W, float H)
    {
        stickCenter = new Vector2(150f, H - 160f);
        stick = new Rect(stickCenter.x - StickR, stickCenter.y - StickR, StickR * 2f, StickR * 2f);
        float bw = 118f, bh = 74f, gap = 8f;
        float baseX = W - (bw * 4f + gap * 3f) - 20f, baseY = H - (bh * 2f + gap) - 20f;
        for (int i = 0; i < 8; i++)
            abilityRects[i] = new Rect(baseX + (i % 4) * (bw + gap), baseY + (i / 4) * (bh + gap), bw, bh);
        elementRect = new Rect(W - 150f, 90f, 130f, 48f);
    }

    int AbilityAt(Vector2 p)
    {
        for (int i = 0; i < 8; i++) if (abilityRects[i].Contains(p)) return i;
        return -1;
    }

    public void Update(float W, float H)
    {
        Layout(W, H);
        move = Vector2.zero;
        nextElement = false;
        casts.Clear();

        for (int i = 0; i < Input.touchCount; i++)
        {
            Touch t = Input.GetTouch(i);
            Vector2 p = new Vector2(t.position.x, H - t.position.y);
            bool ended = t.phase == TouchPhase.Ended || t.phase == TouchPhase.Canceled;

            if (t.phase == TouchPhase.Began)
            {
                int ab = AbilityAt(p);
                if (ab >= 0) casts.Add(ab + 1);
                else if (elementRect.Contains(p)) nextElement = true;
                else if (Vector2.Distance(p, stickCenter) < StickR * 1.6f && stickId < 0) stickId = t.fingerId;
                else if (p.x > W * 0.4f && aimId < 0) aimId = t.fingerId;
            }

            if (t.fingerId == stickId)
            {
                if (ended) stickId = -1;
                else
                {
                    Vector2 d = (p - stickCenter) / StickR;
                    if (d.magnitude > 1f) d = d.normalized;
                    move = new Vector2(d.x, -d.y); // экран вверх = вперёд (z+)
                }
            }

            if (t.fingerId == aimId)
            {
                if (ended) aimId = -1;
                else { aimScreen = p; hasAim = true; }
            }
        }
        attack = aimId >= 0;
    }
}
