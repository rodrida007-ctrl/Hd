using UnityEngine;

// Короткая анимация: шар расширяется и гаснет (тает масштабом).
public class Burst : MonoBehaviour
{
    float t, life, maxRadius;

    public static void Spawn(Vector3 pos, float radius, Color col, float life)
    {
        var go = GameObject.CreatePrimitive(PrimitiveType.Sphere);
        go.name = "Burst";
        go.transform.position = pos;
        Destroy(go.GetComponent<Collider>());
        go.GetComponent<Renderer>().material.color = col;
        var b = go.AddComponent<Burst>();
        b.life = life; b.maxRadius = radius;
    }

    void Update()
    {
        t += Time.deltaTime;
        float k = Mathf.Clamp01(t / life);
        // Расширение с лёгким ускорением, затем исчезновение
        float s = Mathf.Lerp(0.1f, maxRadius * 2f, 1f - (1f - k) * (1f - k));
        transform.localScale = Vector3.one * s * (k < 1f ? 1f : 0f);
        if (k >= 1f) Destroy(gameObject);
    }
}
