using System.Numerics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Wyden.UI.Rendering;

/// <summary>
/// Нативный перспективно-корректный 3D Z-buffer рендерер персонажа Minecraft (без WebView и OpenGL-глюков).
/// Поддерживает модели Classic (4px) и Slim (3px), второй слой текстуры (overlay) с альфа-вырезанием,
/// плащ за спиной с углом наклона и анимации Idle / Walk.
/// </summary>
public sealed class MinecraftCharacterRenderer
{
    private readonly struct ScreenVertex
    {
        public readonly float X;
        public readonly float Y;
        public readonly float InvZ;
        public readonly float UOverZ;
        public readonly float VOverZ;

        public ScreenVertex(float x, float y, float invZ, float uOverZ, float vOverZ)
        {
            X = x;
            Y = y;
            InvZ = invZ;
            UOverZ = uOverZ;
            VOverZ = vOverZ;
        }
    }

    private readonly struct QuadFace
    {
        public readonly Vector3 V0, V1, V2, V3;
        public readonly Vector3 Normal;
        public readonly float U0, V0Tex, U1, V1Tex;

        public QuadFace(Vector3 v0, Vector3 v1, Vector3 v2, Vector3 v3, Vector3 normal, float u0, float v0Tex, float u1, float v1Tex)
        {
            V0 = v0;
            V1 = v1;
            V2 = v2;
            V3 = v3;
            Normal = normal;
            U0 = u0;
            V0Tex = v0Tex;
            U1 = u1;
            V1Tex = v1Tex;
        }
    }

    private int _outWidth;
    private int _outHeight;
    private int _width;
    private int _height;
    private int[] _colorBuffer = [];
    private int[] _downsampledRow = [];
    private float[] _depthBuffer = [];
    private WriteableBitmap? _bitmap;

    // Light direction in world space (slightly front-top-right, crisp Minecraft voxel shading)
    private static readonly Vector3 LightDir = Vector3.Normalize(new Vector3(0.35f, 0.72f, 0.60f));

    private static readonly Lazy<PixelTexture> OakPlankTex = new(BuildOakPlankTexture);
    private static readonly Lazy<PixelTexture> StonePlinthTex = new(BuildStonePlinthTexture);

    public WriteableBitmap Render(
        int width,
        int height,
        PixelTexture skin,
        PixelTexture? cape,
        bool isSlim,
        float yawDegrees,
        float pitchDegrees,
        float zoom,
        float animTimeSeconds,
        bool isWalking,
        float centerXFraction = 0.50f,
        float centerYFraction = 0.52f,
        bool showPedestal = false)
    {
        width = Math.Clamp(width, 64, 1400);
        height = Math.Clamp(height, 64, 1400);

        // 2x SSAA supersampling eliminates jagged 3D staircase aliasing completely
        EnsureBuffers(width, height);

        Array.Clear(_colorBuffer);
        Array.Fill(_depthBuffer, 0f); // Stores 1/Z (larger = closer)

        // Perspective camera setup in 2x supersampled pixel space.
        // Scale focal length by both height AND width so narrow window widths smoothly shrink the model
        // instead of cropping the arms/head against the viewport edges.
        var fovRad = 32f * MathF.PI / 180f;
        var effectiveHeight = MathF.Min(_height, _width * 1.48f);
        var focal = (effectiveHeight * 0.5f) / MathF.Tan(fovRad * 0.5f);
        var centerX = _width * centerXFraction;
        var centerY = _height * centerYFraction;
        var cameraDist = 68f / Math.Clamp(zoom, 0.55f, 1.65f);
        var targetY = showPedestal ? 14.6f : 16.4f;

        var yawRad = yawDegrees * MathF.PI / 180f;
        var pitchRad = pitchDegrees * MathF.PI / 180f;

        var rotWorld = Matrix4x4.CreateRotationY(yawRad) * Matrix4x4.CreateRotationX(pitchRad);

        // Animation angles (ZERO vertical bobbing in Idle so feet stay rock-solid with zero pixel shimmer)
        float armSwing;
        float legSwing;
        float headYaw;
        float headPitch;
        float armOut;
        float capeTilt;
        float bobY;

        if (isWalking)
        {
            var walk = MathF.Sin(animTimeSeconds * 5.2f);
            armSwing = walk * 0.52f;
            legSwing = -walk * 0.56f;
            headYaw = MathF.Sin(animTimeSeconds * 1.4f) * 0.06f;
            headPitch = 0.02f;
            armOut = 0.04f;
            capeTilt = 0.44f + MathF.Abs(walk) * 0.14f;
            bobY = MathF.Abs(MathF.Cos(animTimeSeconds * 5.2f)) * 0.35f;
        }
        else
        {
            var breath = MathF.Sin(animTimeSeconds * 1.6f);
            armSwing = breath * 0.024f;
            legSwing = 0f;
            headYaw = MathF.Sin(animTimeSeconds * 0.75f) * 0.045f;
            headPitch = 0f;
            armOut = 0.032f + (breath + 1f) * 0.008f;
            capeTilt = 0.18f + MathF.Sin(animTimeSeconds * 1.9f) * 0.045f;
            bobY = 0f;
        }

        if (showPedestal)
        {
            RenderTiledBlock(OakPlankTex.Value, new Vector3(0f, -1.1f, 0f), 9.0f, 1.1f, 9.0f, rotWorld, cameraDist, targetY, focal, centerX, centerY);
            RenderTiledBlock(StonePlinthTex.Value, new Vector3(0f, -3.5f, 0f), 9.6f, 1.3f, 9.6f, rotWorld, cameraDist, targetY, focal, centerX, centerY);
        }
        else
        {
            DrawGroundShadow(rotWorld, cameraDist, targetY, focal, centerX, centerY, isWalking, bobY);
        }

        var rootTranslate = Matrix4x4.CreateTranslation(0f, bobY, 0f);

        // 1. Head + Head Overlay (+0.5 inflate)
        var headMat = Matrix4x4.CreateRotationX(headPitch)
                      * Matrix4x4.CreateRotationY(headYaw)
                      * Matrix4x4.CreateTranslation(0f, 24f, 0f)
                      * rootTranslate;
        RenderBox(skin, false, 8, 8, 8, 0, 0, new Vector3(0, 4, 0), 0f, headMat, rotWorld, cameraDist, targetY, focal, centerX, centerY);
        RenderBox(skin, true, 8, 8, 8, 32, 0, new Vector3(0, 4, 0), 0.5f, headMat, rotWorld, cameraDist, targetY, focal, centerX, centerY);

        // 2. Torso + Jacket Overlay (+0.25 inflate)
        var torsoMat = Matrix4x4.CreateTranslation(0f, 18f, 0f) * rootTranslate;
        RenderBox(skin, false, 8, 12, 4, 16, 16, Vector3.Zero, 0f, torsoMat, rotWorld, cameraDist, targetY, focal, centerX, centerY);
        RenderBox(skin, true, 8, 12, 4, 16, 32, Vector3.Zero, 0.25f, torsoMat, rotWorld, cameraDist, targetY, focal, centerX, centerY);

        // 3. Arms (Classic 4px or Slim 3px) + Sleeves Overlay
        var armW = isSlim ? 3 : 4;
        var armPivotX = isSlim ? 5.5f : 6f;

        // Right arm (-X in character space)
        var rightArmMat = Matrix4x4.CreateRotationZ(-armOut)
                          * Matrix4x4.CreateRotationX(armSwing)
                          * Matrix4x4.CreateTranslation(-armPivotX, 22f, 0f)
                          * rootTranslate;
        RenderBox(skin, false, armW, 12, 4, 40, 16, new Vector3(0, -4, 0), 0f, rightArmMat, rotWorld, cameraDist, targetY, focal, centerX, centerY);
        RenderBox(skin, true, armW, 12, 4, 40, 32, new Vector3(0, -4, 0), 0.25f, rightArmMat, rotWorld, cameraDist, targetY, focal, centerX, centerY);

        // Left arm (+X in character space)
        var leftArmMat = Matrix4x4.CreateRotationZ(armOut)
                         * Matrix4x4.CreateRotationX(-armSwing)
                         * Matrix4x4.CreateTranslation(armPivotX, 22f, 0f)
                         * rootTranslate;
        RenderBox(skin, false, armW, 12, 4, 32, 48, new Vector3(0, -4, 0), 0f, leftArmMat, rotWorld, cameraDist, targetY, focal, centerX, centerY);
        RenderBox(skin, true, armW, 12, 4, 48, 48, new Vector3(0, -4, 0), 0.25f, leftArmMat, rotWorld, cameraDist, targetY, focal, centerX, centerY);

        // 4. Legs + Pants Overlays
        var rightLegMat = Matrix4x4.CreateRotationX(legSwing)
                          * Matrix4x4.CreateTranslation(-2f, 12f, 0f)
                          * rootTranslate;
        RenderBox(skin, false, 4, 12, 4, 0, 16, new Vector3(0, -6, 0), 0f, rightLegMat, rotWorld, cameraDist, targetY, focal, centerX, centerY);
        RenderBox(skin, true, 4, 12, 4, 0, 32, new Vector3(0, -6, 0), 0.25f, rightLegMat, rotWorld, cameraDist, targetY, focal, centerX, centerY);

        var leftLegMat = Matrix4x4.CreateRotationX(-legSwing)
                         * Matrix4x4.CreateTranslation(2f, 12f, 0f)
                         * rootTranslate;
        RenderBox(skin, false, 4, 12, 4, 16, 48, new Vector3(0, -6, 0), 0f, leftLegMat, rotWorld, cameraDist, targetY, focal, centerX, centerY);
        RenderBox(skin, true, 4, 12, 4, 0, 48, new Vector3(0, -6, 0), 0.25f, leftLegMat, rotWorld, cameraDist, targetY, focal, centerX, centerY);

        // 5. Optional Cape behind the back with resting tilt
        if (cape is not null)
        {
            var capeMat = Matrix4x4.CreateRotationX(capeTilt)
                          * Matrix4x4.CreateTranslation(0f, 23.6f, -2.35f)
                          * rootTranslate;
            RenderCapeBox(cape, 10, 16, 1, new Vector3(0, -8f, -0.5f), capeMat, rotWorld, cameraDist, targetY, focal, centerX, centerY);
        }

        CopyBufferToBitmap();
        return _bitmap!;
    }

    private void EnsureBuffers(int outWidth, int outHeight)
    {
        if (_outWidth == outWidth && _outHeight == outHeight && _bitmap is not null)
            return;

        _outWidth = outWidth;
        _outHeight = outHeight;
        _width = outWidth * 2;
        _height = outHeight * 2;
        _colorBuffer = new int[_width * _height];
        _downsampledRow = new int[outWidth];
        _depthBuffer = new float[_width * _height];
        _bitmap?.Dispose();
        _bitmap = new WriteableBitmap(new PixelSize(outWidth, outHeight), new Avalonia.Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
    }

    private void DrawGroundShadow(
        Matrix4x4 rotWorld,
        float cameraDist,
        float targetY,
        float focal,
        float cx,
        float cy,
        bool isWalking,
        float bobY)
    {
        // True 3D perspective-projected ground contact shadow on plane y = -0.26 (directly beneath boot soles).
        // Rotates with character yaw and foreshortens with camera pitch so feet always sit solidly on top of it.
        const float groundY = -0.26f;
        var yRel = groundY - targetY;

        var planeNormal = Vector3.TransformNormal(Vector3.UnitY, rotWorld);
        var pCenter = Vector3.Transform(new Vector3(0f, yRel, 0f), rotWorld);
        var zCenter = cameraDist - pCenter.Z;
        if (zCenter <= 1f)
            return;

        var toCam = Vector3.Normalize(new Vector3(-pCenter.X, -pCenter.Y, zCenter));
        var facing = Vector3.Dot(planeNormal, toCam);
        if (facing <= 0.02f)
            return;

        // Smoothly fade shadow out as camera dips near/below floor level
        var tVis = Math.Clamp((facing - 0.015f) / 0.12f, 0f, 1f);
        var strength = tVis * tVis * (3f - 2f * tVis) * (1f - bobY * 0.22f);

        var halfX = 9.8f;
        var halfZ = isWalking ? 8.8f : 7.4f;

        if (!TryProjectShadowCorner(-halfX, yRel, -halfZ, -1f, -1f, rotWorld, cameraDist, focal, cx, cy, out var sv0) ||
            !TryProjectShadowCorner(halfX, yRel, -halfZ, 1f, -1f, rotWorld, cameraDist, focal, cx, cy, out var sv1) ||
            !TryProjectShadowCorner(halfX, yRel, halfZ, 1f, 1f, rotWorld, cameraDist, focal, cx, cy, out var sv2) ||
            !TryProjectShadowCorner(-halfX, yRel, halfZ, -1f, 1f, rotWorld, cameraDist, focal, cx, cy, out var sv3))
        {
            return;
        }

        RasterizeShadowTriangle(sv0, sv1, sv2, halfX, halfZ, isWalking, strength);
        RasterizeShadowTriangle(sv0, sv2, sv3, halfX, halfZ, isWalking, strength);
    }

    private static bool TryProjectShadowCorner(
        float wx,
        float wy,
        float wz,
        float u,
        float v,
        Matrix4x4 rotWorld,
        float cameraDist,
        float focal,
        float cx,
        float cy,
        out ScreenVertex vertex)
    {
        var p = Vector3.Transform(new Vector3(wx, wy, wz), rotWorld);
        var z = cameraDist - p.Z;
        if (z <= 1f)
        {
            vertex = default;
            return false;
        }

        var invZ = 1f / z;
        var sx = cx + p.X * focal * invZ;
        var sy = cy - p.Y * focal * invZ;
        vertex = new ScreenVertex(sx, sy, invZ, u * invZ, v * invZ);
        return true;
    }

    private void RasterizeShadowTriangle(
        ScreenVertex a,
        ScreenVertex b,
        ScreenVertex c,
        float halfX,
        float halfZ,
        bool isWalking,
        float strength)
    {
        var minX = Math.Max(0, (int)MathF.Floor(MathF.Min(a.X, MathF.Min(b.X, c.X))));
        var maxX = Math.Min(_width - 1, (int)MathF.Ceiling(MathF.Max(a.X, MathF.Max(b.X, c.X))));
        var minY = Math.Max(0, (int)MathF.Floor(MathF.Min(a.Y, MathF.Min(b.Y, c.Y))));
        var maxY = Math.Min(_height - 1, (int)MathF.Ceiling(MathF.Max(a.Y, MathF.Max(b.Y, c.Y))));
        if (minX > maxX || minY > maxY)
            return;

        var area = EdgeFunction(a.X, a.Y, b.X, b.Y, c.X, c.Y);
        if (MathF.Abs(area) < 0.0001f)
            return;

        var invArea = 1f / area;
        var dx01 = b.X - a.X;
        var dy01 = b.Y - a.Y;
        var dx12 = c.X - b.X;
        var dy12 = c.Y - b.Y;
        var dx20 = a.X - c.X;
        var dy20 = a.Y - c.Y;

        var invFootX = 1f / 5.4f;
        var invFootZ = 1f / (isWalking ? 4.8f : 3.6f);

        for (var y = minY; y <= maxY; y++)
        {
            var py = y + 0.5f;
            var rowOffset = y * _width;

            for (var x = minX; x <= maxX; x++)
            {
                var px = x + 0.5f;

                var w0 = (px - b.X) * dy12 - (py - b.Y) * dx12;
                var w1 = (px - c.X) * dy20 - (py - c.Y) * dx20;
                var w2 = (px - a.X) * dy01 - (py - a.Y) * dx01;

                if (area > 0f)
                {
                    if (w0 < 0f || w1 < 0f || w2 < 0f) continue;
                }
                else
                {
                    if (w0 > 0f || w1 > 0f || w2 > 0f) continue;
                }

                w0 *= invArea;
                w1 *= invArea;
                w2 *= invArea;

                var invZ = w0 * a.InvZ + w1 * b.InvZ + w2 * c.InvZ;
                if (invZ <= 0f)
                    continue;

                var z = 1f / invZ;
                var u = (w0 * a.UOverZ + w1 * b.UOverZ + w2 * c.UOverZ) * z;
                var v = (w0 * a.VOverZ + w1 * b.VOverZ + w2 * c.VOverZ) * z;

                // Soft feathered ambient ground shadow with smooth C1 falloff (visible even on dark #121418 themes)
                var r2 = u * u + v * v;
                if (r2 >= 1f)
                    continue;

                var oneMinusR2 = 1f - r2;
                var ambient = oneMinusR2 * oneMinusR2;

                // Tight darker contact shadow directly beneath the feet footprint
                var fx = (u * halfX) * invFootX;
                var fz = (v * halfZ) * invFootZ;
                var rf2 = fx * fx + fz * fz;
                var contact = rf2 < 1f ? (1f - rf2) * (1f - rf2) : 0f;

                var alpha = (byte)Math.Clamp((int)((156f * ambient + 64f * contact) * strength + 0.5f), 0, 208);
                if (alpha == 0)
                    continue;

                _colorBuffer[rowOffset + x] = unchecked((int)((uint)alpha << 24));
            }
        }
    }

    private void RenderBox(
        PixelTexture texture,
        bool isOverlay,
        int texW,
        int texH,
        int texD,
        int uOrigin,
        int vOrigin,
        Vector3 localCenter,
        float inflate,
        Matrix4x4 partMatrix,
        Matrix4x4 rotWorld,
        float cameraDist,
        float targetY,
        float focal,
        float cx,
        float cy)
    {
        var hx = texW * 0.5f + inflate;
        var hy = texH * 0.5f + inflate;
        var hz = texD * 0.5f + inflate;

        var invTexW = 1f / 64f;
        var invTexH = 1f / 64f;

        RenderCuboidInternal(
            texture, isOverlay,
            localCenter, hx, hy, hz,
            uOrigin, vOrigin, texW, texH, texD,
            invTexW, invTexH,
            partMatrix, rotWorld, cameraDist, targetY, focal, cx, cy);
    }

    private void RenderCapeBox(
        PixelTexture capeTexture,
        int texW,
        int texH,
        int texD,
        Vector3 localCenter,
        Matrix4x4 partMatrix,
        Matrix4x4 rotWorld,
        float cameraDist,
        float targetY,
        float focal,
        float cx,
        float cy)
    {
        var hx = texW * 0.5f;
        var hy = texH * 0.5f;
        var hz = texD * 0.5f;

        // Standard Minecraft cape texture is 64x32 aspect ratio
        RenderCuboidInternal(
            capeTexture, false,
            localCenter, hx, hy, hz,
            0, 0, texW, texH, texD,
            1f / 64f, 1f / 32f,
            partMatrix, rotWorld, cameraDist, targetY, focal, cx, cy,
            isCape: true);
    }

    private void RenderCuboidInternal(
        PixelTexture texture,
        bool isOverlay,
        Vector3 c,
        float hx,
        float hy,
        float hz,
        int u,
        int v,
        int w,
        int h,
        int d,
        float invW,
        float invH,
        Matrix4x4 partMatrix,
        Matrix4x4 rotWorld,
        float cameraDist,
        float targetY,
        float focal,
        float cx,
        float cy,
        bool isCape = false)
    {
        // 8 corners in local part space
        var p000 = new Vector3(c.X - hx, c.Y - hy, c.Z - hz);
        var p100 = new Vector3(c.X + hx, c.Y - hy, c.Z - hz);
        var p110 = new Vector3(c.X + hx, c.Y + hy, c.Z - hz);
        var p010 = new Vector3(c.X - hx, c.Y + hy, c.Z - hz);

        var p001 = new Vector3(c.X - hx, c.Y - hy, c.Z + hz);
        var p101 = new Vector3(c.X + hx, c.Y - hy, c.Z + hz);
        var p111 = new Vector3(c.X + hx, c.Y + hy, c.Z + hz);
        var p011 = new Vector3(c.X - hx, c.Y + hy, c.Z + hz);

        // For a cape, the outward-facing visible back of the cape (-Z) displays the primary emblem at (1, 1, 10x16).
        float frontU0, frontU1, backU0, backU1;
        if (isCape)
        {
            backU0 = (u + d) * invW;
            backU1 = (u + d + w) * invW;
            frontU0 = (u + d + w + d) * invW;
            frontU1 = (u + d + w + d + w) * invW;
        }
        else
        {
            frontU0 = (u + d) * invW;
            frontU1 = (u + d + w) * invW;
            backU0 = (u + d + w + d) * invW;
            backU1 = (u + d + w + d + w) * invW;
        }

        ReadOnlySpan<QuadFace> faces =
        [
            // Front (+Z): top-left, top-right, bottom-right, bottom-left
            new QuadFace(p011, p111, p101, p001, Vector3.UnitZ,
                frontU0, (v + d) * invH, frontU1, (v + d + h) * invH),

            // Back (-Z): viewed from behind -> top-left is +X, top-right is -X
            new QuadFace(p110, p010, p000, p100, -Vector3.UnitZ,
                backU0, (v + d) * invH, backU1, (v + d + h) * invH),

            // Right (-X, character's right / viewer's left)
            new QuadFace(p010, p011, p001, p000, -Vector3.UnitX,
                u * invW, (v + d) * invH, (u + d) * invW, (v + d + h) * invH),

            // Left (+X, character's left / viewer's right)
            new QuadFace(p111, p110, p100, p101, Vector3.UnitX,
                (u + d + w) * invW, (v + d) * invH, (u + d + w + d) * invW, (v + d + h) * invH),

            // Top (+Y)
            new QuadFace(p010, p110, p111, p011, Vector3.UnitY,
                (u + d) * invW, v * invH, (u + d + w) * invW, (v + d) * invH),

            // Bottom (-Y): Front (+Z: p001, p101) maps to v + d; Back (-Z: p100, p000) maps to v (Mojang ModelPart.Cube / skinview3d)
            new QuadFace(p001, p101, p100, p000, -Vector3.UnitY,
                (u + d + w) * invW, (v + d) * invH, (u + d + w + w) * invW, v * invH)
        ];

        var centerOffset = Matrix4x4.CreateTranslation(0f, -targetY, 0f);
        var modelView = partMatrix * centerOffset * rotWorld;

        foreach (ref readonly var face in faces)
        {
            var mv0 = Vector3.Transform(face.V0, modelView);
            var mv1 = Vector3.Transform(face.V1, modelView);
            var mv2 = Vector3.Transform(face.V2, modelView);
            var mv3 = Vector3.Transform(face.V3, modelView);

            var wn = Vector3.Normalize(Vector3.TransformNormal(face.Normal, modelView));

            // Back-face culling for solid body parts (overlay stays double-sided so thin edges never vanish)
            var faceCenter = (mv0 + mv2) * 0.5f;
            var toCamera = new Vector3(-faceCenter.X, -faceCenter.Y, cameraDist - faceCenter.Z);
            if (!isOverlay && Vector3.Dot(wn, toCamera) <= 0f)
                continue;

            var ndl = MathF.Max(0f, Vector3.Dot(wn, LightDir));
            // Crisp Minecraft-style shading range (0.64 ambient .. 1.06 lit)
            var shade = 0.66f + ndl * 0.38f;
            if (isOverlay && Vector3.Dot(wn, toCamera) < 0f)
                shade = 0.58f;

            var sv0 = Project(mv0, face.U0, face.V0Tex, cameraDist, focal, cx, cy);
            var sv1 = Project(mv1, face.U1, face.V0Tex, cameraDist, focal, cx, cy);
            var sv2 = Project(mv2, face.U1, face.V1Tex, cameraDist, focal, cx, cy);
            var sv3 = Project(mv3, face.U0, face.V1Tex, cameraDist, focal, cx, cy);

            if (sv0.InvZ <= 0f || sv1.InvZ <= 0f || sv2.InvZ <= 0f || sv3.InvZ <= 0f)
                continue;

            var minU = MathF.Min(face.U0, face.U1);
            var maxU = MathF.Max(face.U0, face.U1);
            var minV = MathF.Min(face.V0Tex, face.V1Tex);
            var maxV = MathF.Max(face.V0Tex, face.V1Tex);
            var minTx = Math.Clamp((int)MathF.Floor(minU * texture.Width + 1e-4f), 0, texture.Width - 1);
            var maxTx = Math.Clamp((int)MathF.Ceiling(maxU * texture.Width - 1e-4f) - 1, minTx, texture.Width - 1);
            var minTy = Math.Clamp((int)MathF.Floor(minV * texture.Height + 1e-4f), 0, texture.Height - 1);
            var maxTy = Math.Clamp((int)MathF.Ceiling(maxV * texture.Height - 1e-4f) - 1, minTy, texture.Height - 1);

            RasterizeTriangle(sv0, sv1, sv2, texture, isOverlay, shade, minTx, maxTx, minTy, maxTy);
            RasterizeTriangle(sv0, sv2, sv3, texture, isOverlay, shade, minTx, maxTx, minTy, maxTy);
        }
    }

    private static ScreenVertex Project(Vector3 mv, float u, float v, float cameraDist, float focal, float cx, float cy)
    {
        var z = cameraDist - mv.Z;
        if (z <= 0.5f)
            return new ScreenVertex(0, 0, -1f, 0, 0);

        var invZ = 1f / z;
        var sx = cx + mv.X * focal * invZ;
        var sy = cy - mv.Y * focal * invZ;
        return new ScreenVertex(sx, sy, invZ, u * invZ, v * invZ);
    }

    private void RasterizeTriangle(
        in ScreenVertex a,
        in ScreenVertex b,
        in ScreenVertex c,
        PixelTexture texture,
        bool alphaCutout,
        float shade,
        int minTx,
        int maxTx,
        int minTy,
        int maxTy)
    {
        var minX = Math.Max(0, (int)MathF.Floor(MathF.Min(a.X, MathF.Min(b.X, c.X))));
        var maxX = Math.Min(_width - 1, (int)MathF.Ceiling(MathF.Max(a.X, MathF.Max(b.X, c.X))));
        var minY = Math.Max(0, (int)MathF.Floor(MathF.Min(a.Y, MathF.Min(b.Y, c.Y))));
        var maxY = Math.Min(_height - 1, (int)MathF.Ceiling(MathF.Max(a.Y, MathF.Max(b.Y, c.Y))));

        if (minX > maxX || minY > maxY)
            return;

        var area = EdgeFunction(a.X, a.Y, b.X, b.Y, c.X, c.Y);
        if (MathF.Abs(area) < 1e-4f)
            return;

        var invArea = 1f / area;
        var texW = texture.Width;
        var texH = texture.Height;
        var texPixels = texture.Pixels;

        var dx01 = b.X - a.X;
        var dy01 = b.Y - a.Y;
        var dx12 = c.X - b.X;
        var dy12 = c.Y - b.Y;
        var dx20 = a.X - c.X;
        var dy20 = a.Y - c.Y;

        for (var y = minY; y <= maxY; y++)
        {
            var py = y + 0.5f;
            var rowOffset = y * _width;

            for (var x = minX; x <= maxX; x++)
            {
                var px = x + 0.5f;

                var w0 = (px - b.X) * dy12 - (py - b.Y) * dx12;
                var w1 = (px - c.X) * dy20 - (py - c.Y) * dx20;
                var w2 = (px - a.X) * dy01 - (py - a.Y) * dx01;

                if (area > 0f)
                {
                    if (w0 < 0f || w1 < 0f || w2 < 0f) continue;
                }
                else
                {
                    if (w0 > 0f || w1 > 0f || w2 > 0f) continue;
                }

                w0 *= invArea;
                w1 *= invArea;
                w2 *= invArea;

                var invZ = w0 * a.InvZ + w1 * b.InvZ + w2 * c.InvZ;
                var idx = rowOffset + x;
                if (invZ <= _depthBuffer[idx])
                    continue;

                var z = 1f / invZ;
                var u = (w0 * a.UOverZ + w1 * b.UOverZ + w2 * c.UOverZ) * z;
                var v = (w0 * a.VOverZ + w1 * b.VOverZ + w2 * c.VOverZ) * z;

                var tx = Math.Clamp((int)MathF.Floor(u * texW), minTx, maxTx);
                var ty = Math.Clamp((int)MathF.Floor(v * texH), minTy, maxTy);
                var texel = texPixels[ty * texW + tx];

                var alpha = (texel >> 24) & 0xFF;
                if (alphaCutout && alpha < 16)
                    continue;

                var r = Math.Clamp((int)(((texel >> 16) & 0xFF) * shade), 0, 255);
                var g = Math.Clamp((int)(((texel >> 8) & 0xFF) * shade), 0, 255);
                var bl = Math.Clamp((int)((texel & 0xFF) * shade), 0, 255);

                if (alphaCutout && alpha < 255)
                {
                    var dst = unchecked((uint)_colorBuffer[idx]);
                    var da = (dst >> 24) & 0xFF;
                    var invA = 255u - alpha;
                    var outR = (uint)((r * (int)alpha + (int)((dst >> 16) & 0xFF) * (int)invA) / 255);
                    var outG = (uint)((g * (int)alpha + (int)((dst >> 8) & 0xFF) * (int)invA) / 255);
                    var outB = (uint)((bl * (int)alpha + (int)(dst & 0xFF) * (int)invA) / 255);
                    var outA = Math.Min(255u, alpha + (da * invA) / 255u);
                    _colorBuffer[idx] = unchecked((int)((outA << 24) | (outR << 16) | (outG << 8) | outB));
                    if (da == 0)
                        _depthBuffer[idx] = invZ;
                }
                else
                {
                    _depthBuffer[idx] = invZ;
                    _colorBuffer[idx] = unchecked((int)(0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | (uint)bl));
                }
            }
        }
    }

    private static float EdgeFunction(float ax, float ay, float bx, float by, float cx, float cy) =>
        (cx - ax) * (by - ay) - (cy - ay) * (bx - ax);

    private void CopyBufferToBitmap()
    {
        if (_bitmap is null) return;

        using var fb = _bitmap.Lock();
        for (var y = 0; y < _outHeight; y++)
        {
            var r0 = (y * 2) * _width;
            var r1 = r0 + _width;

            for (var x = 0; x < _outWidth; x++)
            {
                var sx = x * 2;
                var p0 = unchecked((uint)_colorBuffer[r0 + sx]);
                var p1 = unchecked((uint)_colorBuffer[r0 + sx + 1]);
                var p2 = unchecked((uint)_colorBuffer[r1 + sx]);
                var p3 = unchecked((uint)_colorBuffer[r1 + sx + 1]);

                if ((p0 | p1 | p2 | p3) == 0u)
                {
                    _downsampledRow[x] = 0;
                    continue;
                }

                var a = (((p0 >> 24) & 0xFF) + ((p1 >> 24) & 0xFF) + ((p2 >> 24) & 0xFF) + ((p3 >> 24) & 0xFF)) >> 2;
                if (a == 0)
                {
                    _downsampledRow[x] = 0;
                    continue;
                }

                // Buffer already stores premultiplied BGRA (opaque pixels or black ground shadow)
                var r = (((p0 >> 16) & 0xFF) + ((p1 >> 16) & 0xFF) + ((p2 >> 16) & 0xFF) + ((p3 >> 16) & 0xFF)) >> 2;
                var g = (((p0 >> 8) & 0xFF) + ((p1 >> 8) & 0xFF) + ((p2 >> 8) & 0xFF) + ((p3 >> 8) & 0xFF)) >> 2;
                var b = ((p0 & 0xFF) + (p1 & 0xFF) + (p2 & 0xFF) + (p3 & 0xFF)) >> 2;
                _downsampledRow[x] = unchecked((int)((a << 24) | (r << 16) | (g << 8) | b));
            }

            var dst = IntPtr.Add(fb.Address, y * fb.RowBytes);
            Marshal.Copy(_downsampledRow, 0, dst, _outWidth);
        }
    }

    public void Dispose()
    {
        _bitmap?.Dispose();
        _bitmap = null;
        _outWidth = 0;
        _outHeight = 0;
        _width = 0;
        _height = 0;
    }

    /// <summary>
    /// Генерирует статичное 3D-превью персонажа в полный рост для карточек в галерее скинов (в стиле Modrinth).
    /// </summary>
    public static WriteableBitmap RenderFullBodyThumbnail(
        PixelTexture skin,
        PixelTexture? cape,
        bool isSlim,
        int width = 180,
        int height = 220)
    {
        var renderer = new MinecraftCharacterRenderer();
        var bmp = renderer.Render(
            width,
            height,
            skin,
            cape,
            isSlim,
            yawDegrees: -20f,
            pitchDegrees: 6f,
            zoom: 1.05f,
            animTimeSeconds: 0.4f,
            isWalking: false,
            centerXFraction: 0.50f,
            centerYFraction: 0.56f);

        // Detach ownership so caller owns the WriteableBitmap cleanly
        renderer._bitmap = null;
        return bmp;
    }

    private void RenderTiledBlock(
        PixelTexture tileTex,
        Vector3 center,
        float hx,
        float hy,
        float hz,
        Matrix4x4 rotWorld,
        float cameraDist,
        float targetY,
        float focal,
        float cx,
        float cy)
    {
        var p000 = new Vector3(center.X - hx, center.Y - hy, center.Z - hz);
        var p100 = new Vector3(center.X + hx, center.Y - hy, center.Z - hz);
        var p110 = new Vector3(center.X + hx, center.Y + hy, center.Z - hz);
        var p010 = new Vector3(center.X - hx, center.Y + hy, center.Z - hz);

        var p001 = new Vector3(center.X - hx, center.Y - hy, center.Z + hz);
        var p101 = new Vector3(center.X + hx, center.Y - hy, center.Z + hz);
        var p111 = new Vector3(center.X + hx, center.Y + hy, center.Z + hz);
        var p011 = new Vector3(center.X - hx, center.Y + hy, center.Z + hz);

        ReadOnlySpan<QuadFace> faces =
        [
            new QuadFace(p011, p111, p101, p001, Vector3.UnitZ, 0f, 0f, 1f, 0.30f),
            new QuadFace(p110, p010, p000, p100, -Vector3.UnitZ, 0f, 0f, 1f, 0.30f),
            new QuadFace(p010, p011, p001, p000, -Vector3.UnitX, 0f, 0f, 1f, 0.30f),
            new QuadFace(p111, p110, p100, p101, Vector3.UnitX, 0f, 0f, 1f, 0.30f),
            new QuadFace(p010, p110, p111, p011, Vector3.UnitY, 0f, 0f, 1f, 1f),
            new QuadFace(p001, p101, p100, p000, -Vector3.UnitY, 0f, 0f, 1f, 1f)
        ];

        var modelView = Matrix4x4.CreateTranslation(0f, -targetY, 0f) * rotWorld;
        foreach (ref readonly var face in faces)
        {
            var mv0 = Vector3.Transform(face.V0, modelView);
            var mv1 = Vector3.Transform(face.V1, modelView);
            var mv2 = Vector3.Transform(face.V2, modelView);
            var mv3 = Vector3.Transform(face.V3, modelView);
            var wn = Vector3.Normalize(Vector3.TransformNormal(face.Normal, modelView));

            var faceCenter = (mv0 + mv2) * 0.5f;
            var toCamera = new Vector3(-faceCenter.X, -faceCenter.Y, cameraDist - faceCenter.Z);
            if (Vector3.Dot(wn, toCamera) <= 0f) continue;

            var ndl = MathF.Max(0f, Vector3.Dot(wn, LightDir));
            var shade = 0.60f + ndl * 0.42f;

            var sv0 = Project(mv0, face.U0, face.V0Tex, cameraDist, focal, cx, cy);
            var sv1 = Project(mv1, face.U1, face.V0Tex, cameraDist, focal, cx, cy);
            var sv2 = Project(mv2, face.U1, face.V1Tex, cameraDist, focal, cx, cy);
            var sv3 = Project(mv3, face.U0, face.V1Tex, cameraDist, focal, cx, cy);

            if (sv0.InvZ <= 0f || sv1.InvZ <= 0f || sv2.InvZ <= 0f || sv3.InvZ <= 0f) continue;
            var tMinTx = Math.Clamp((int)MathF.Floor(MathF.Min(face.U0, face.U1) * tileTex.Width + 1e-4f), 0, tileTex.Width - 1);
            var tMaxTx = Math.Clamp((int)MathF.Ceiling(MathF.Max(face.U0, face.U1) * tileTex.Width - 1e-4f) - 1, tMinTx, tileTex.Width - 1);
            var tMinTy = Math.Clamp((int)MathF.Floor(MathF.Min(face.V0Tex, face.V1Tex) * tileTex.Height + 1e-4f), 0, tileTex.Height - 1);
            var tMaxTy = Math.Clamp((int)MathF.Ceiling(MathF.Max(face.V0Tex, face.V1Tex) * tileTex.Height - 1e-4f) - 1, tMinTy, tileTex.Height - 1);
            RasterizeTriangle(sv0, sv1, sv2, tileTex, false, shade, tMinTx, tMaxTx, tMinTy, tMaxTy);
            RasterizeTriangle(sv0, sv2, sv3, tileTex, false, shade, tMinTx, tMaxTx, tMinTy, tMaxTy);
        }
    }

    private static PixelTexture BuildOakPlankTexture()
    {
        var px = new uint[16 * 16];
        uint[] wood = [0xFFA88352u, 0xFF9C7746u, 0xFFB5905Eu, 0xFF8C683Au];
        const uint seam = 0xFF6B4C28u;
        for (var y = 0; y < 16; y++)
        {
            var isRowSeam = y % 4 == 0;
            for (var x = 0; x < 16; x++)
            {
                var isJoint = (y / 4 % 2 == 0 && x == 7) || (y / 4 % 2 == 1 && x == 15);
                px[y * 16 + x] = (isRowSeam || isJoint)
                    ? seam
                    : wood[(x * 5 + y * 11 + (x ^ y)) & 3];
            }
        }
        return new PixelTexture(16, 16, px);
    }

    private static PixelTexture BuildStonePlinthTexture()
    {
        var px = new uint[16 * 16];
        uint[] stone = [0xFF474C57u, 0xFF3E434Du, 0xFF535966u, 0xFF343841u];
        const uint mortar = 0xFF252830u;
        for (var y = 0; y < 16; y++)
        {
            var isHoriz = y % 4 == 0;
            for (var x = 0; x < 16; x++)
            {
                var isVert = (y / 4 % 2 == 0 && x % 8 == 0) || (y / 4 % 2 == 1 && (x + 4) % 8 == 0);
                px[y * 16 + x] = (isHoriz || isVert)
                    ? mortar
                    : stone[(x * 7 + y * 3 + (x ^ y)) & 3];
            }
        }
        return new PixelTexture(16, 16, px);
    }
}
