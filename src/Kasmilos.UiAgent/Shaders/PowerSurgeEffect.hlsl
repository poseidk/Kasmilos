// Power Surge (Слой 1): волна-раскрытие от внешних границ панели защиты.
// Внутри фронта оверлей прозрачен (видно активное янтарное окно под ним),
// снаружи показывает снимок «обесточенного» состояния. На гребне волны -
// чисто оптические эффекты: выпуклое преломление UV, хроматическая аберрация
// и радиальное размытие, без цветной подкраски. Учитываются 4 карточки:
// внутри них среда оптически плотнее, поэтому фронт слегка запаздывает и
// огибает панели, а на границах карточек преломление усилено.
// Не более 5 выборок текстуры на пиксель.

sampler2D implicitInput : register(s0);

float Progress : register(c0);
float CenterX : register(c1);
float CenterY : register(c2);
float HalfWidth : register(c3);
float HalfHeight : register(c4);
float CornerRadius : register(c5);
float MaxDistance : register(c6);
float ViewWidth : register(c7);
float ViewHeight : register(c8);
float RingWidth : register(c9);
float RefractStrength : register(c10);
float ChromaStrength : register(c11);
float BlurStrength : register(c12);

float2 Card0Min : register(c13);
float2 Card0Size : register(c14);
float2 Card1Min : register(c15);
float2 Card1Size : register(c16);
float2 Card2Min : register(c17);
float2 Card2Size : register(c18);
float2 Card3Min : register(c19);
float2 Card3Size : register(c20);

float SdRoundedBox(float2 p, float2 b, float r)
{
    float2 q = abs(p) - b + r;
    return min(max(q.x, q.y), 0.0) + length(max(q, 0.0)) - r;
}

float2 SdGradient(float2 p, float2 b, float r)
{
    float2 q = abs(p) - b + r;
    float2 s = float2(p.x < 0.0 ? -1.0 : 1.0, p.y < 0.0 ? -1.0 : 1.0);

    if (q.x > 0.0 && q.y > 0.0)
    {
        return normalize(s * q);
    }

    if (q.x > 0.0)
    {
        return float2(s.x, 0.0);
    }

    if (q.y > 0.0)
    {
        return float2(0.0, s.y);
    }

    if (q.x > q.y)
    {
        return float2(s.x, 0.0);
    }

    return float2(0.0, s.y);
}

float2 ClampUv(float2 uv)
{
    return clamp(uv, float2(0.0005, 0.0005), float2(0.9995, 0.9995));
}

void AccumulateCard(
    float2 pixel,
    float2 viewSize,
    float2 minUv,
    float2 sizeUv,
    inout float density)
{
    if (sizeUv.x <= 0.0 || sizeUv.y <= 0.0)
    {
        return;
    }

    float2 cardMin = minUv * viewSize;
    float2 cardSize = sizeUv * viewSize;
    float2 cardCenter = cardMin + (cardSize * 0.5);
    float2 cardHalf = max(cardSize * 0.5, float2(0.5, 0.5));
    float2 q = abs(pixel - cardCenter) - cardHalf;
    float sd = length(max(q, 0.0)) + min(max(q.x, q.y), 0.0);

    density += 1.0 - smoothstep(-5.0, 5.0, sd);
}

float4 main(float2 uv : TEXCOORD) : COLOR
{
    float2 size = float2(ViewWidth, ViewHeight);
    float2 pixel = uv * size;
    float2 p = pixel - float2(CenterX, CenterY);
    float2 halfSize = float2(HalfWidth, HalfHeight);

    float distanceToSource = SdRoundedBox(p, halfSize, CornerRadius);
    float front = Progress * MaxDistance;

    float cardDensity = 0.0;
    AccumulateCard(pixel, size, Card0Min, Card0Size, cardDensity);
    AccumulateCard(pixel, size, Card1Min, Card1Size, cardDensity);
    AccumulateCard(pixel, size, Card2Min, Card2Size, cardDensity);
    AccumulateCard(pixel, size, Card3Min, Card3Size, cardDensity);
    cardDensity = min(cardDensity, 1.0);

    // Внутри карточек оптическая плотность среды выше: фронт слегка запаздывает.
    float delta = (distanceToSource - front) + (cardDensity * 14.0);
    float4 result;

    if (Progress <= 0.0001)
    {
        result = tex2D(implicitInput, uv);
    }
    else if (delta < -1.5)
    {
        // Внутри фронта: оверлей полностью прозрачен.
        result = float4(0.0, 0.0, 0.0, 0.0);
    }
    else
    {
        float2 invSize = float2(1.0 / max(ViewWidth, 1.0), 1.0 / max(ViewHeight, 1.0));
        float2 dir = SdGradient(p, halfSize, CornerRadius);

        float ringWidth = max(RingWidth, 1.0);
        float ring = exp(-(delta * delta) / (ringWidth * ringWidth));

        // Ослабленное преломление: только лёгкий оптический блик и RGB-аберрация,
        // без линзового раздувания и утолщения линий границ карточек.
        float refractScale = 0.70 + (cardDensity * 0.06);
        float chromaScale = 0.65 + (cardDensity * 0.04);
        float blurScale = 0.75;

        float2 uvRefract = ClampUv(uv + dir * (ring * RefractStrength * refractScale) * invSize);
        float2 chroma = dir * (ring * ChromaStrength * chromaScale) * invSize;

        // 3 выборки: расслоение R/G/B по кромкам кольца.
        float r = tex2D(implicitInput, ClampUv(uvRefract + chroma)).r;
        float4 center = tex2D(implicitInput, uvRefract);
        float b = tex2D(implicitInput, ClampUv(uvRefract - chroma)).b;
        float3 rgb = float3(r, center.g, b);

        if (ring > 0.01)
        {
            // 2 выборки: радиальное размытие вдоль вектора движения волны.
            float2 blur = dir * (ring * BlurStrength * blurScale) * invSize;
            float4 blurBehind = tex2D(implicitInput, ClampUv(uvRefract - blur * 0.6));
            float4 blurAhead = tex2D(implicitInput, ClampUv(uvRefract + blur * 1.1));
            float3 blurred = (blurBehind.rgb + blurAhead.rgb) * 0.5;
            rgb = lerp(rgb, blurred, saturate(ring * 0.6));
        }

        float alpha = smoothstep(-1.5, 1.5, delta);
        result = float4(rgb, alpha);
    }

    return result;
}
