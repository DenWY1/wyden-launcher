using System.Numerics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Wyden.UI.Rendering;

public sealed class MinecraftCharacterRenderer
{
    private enum BodyPartKind
    {
        Generic = 0,
        Head = 1,
        Torso = 2,
        RightArm = 3,
        LeftArm = 4,
        RightLeg = 5,
        LeftLeg = 6,
        Cape = 7
    }

    private readonly struct ScreenVertex
    {
        public readonly float X;
        public readonly float Y;
        public readonly float InvZ;
        public readonly float UOverZ;
        public readonly float VOverZ;
        public readonly float AoOverZ;

        public ScreenVertex(float x, float y, float invZ, float uOverZ, float vOverZ, float aoOverZ = 1f)
        {
            X = x;
            Y = y;
            InvZ = invZ;
            UOverZ = uOverZ;
            VOverZ = vOverZ;
            AoOverZ = aoOverZ;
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
    private int _ssaaScale = 2;
    private int _prevMinY;
    private int _prevMaxY = -1;
    private int _curMinY;
    private int _curMaxY = -1;
    private bool _fullClearPending = true;
    private int[] _colorBuffer = [];
    private int[] _downsampledRow = [];
    private ushort[] _depthBuffer = [];
    private WriteableBitmap? _bitmap;

    private static int[]? _sharedColorPool;
    private static ushort[]? _sharedDepthPool;

    public static void ReleasePooledBuffers()
    {
        Interlocked.Exchange(ref _sharedColorPool, null);
        Interlocked.Exchange(ref _sharedDepthPool, null);
    }

    // Studio 3-point lighting: crisp front-top-left key light separates front (+Z) from side (+X),
    // paired with a soft cool fill light so shadowed faces keep depth instead of flattening out.
    private static readonly Vector3 LightDir = Vector3.Normalize(new Vector3(-0.52f, 0.64f, 0.56f));
    private static readonly Vector3 FillLightDir = Vector3.Normalize(new Vector3(0.68f, 0.18f, -0.71f));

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
        bool showPedestal = false,
        bool useSupersampling = true)
    {
        width = Math.Clamp(width, 64, 1400);
        height = Math.Clamp(height, 64, 1400);

        EnsureBuffers(width, height, useSupersampling ? 2 : 1);

        if (_fullClearPending)
        {
            Array.Clear(_colorBuffer, 0, _width * _height);
            Array.Clear(_depthBuffer, 0, _width * _height);
            _prevMinY = 0;
            _prevMaxY = _height - 1;
            _fullClearPending = false;
        }
        else if (_prevMaxY >= _prevMinY)
        {
            var clearStart = _prevMinY * _width;
            var clearLen = (_prevMaxY - _prevMinY + 1) * _width;
            Array.Clear(_colorBuffer, clearStart, clearLen);
            Array.Clear(_depthBuffer, clearStart, clearLen);
        }

        _curMinY = _height;
        _curMaxY = -1;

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

        var hasCape = cape is not null;

        // Head + Head Overlay (+0.5 inflate)
        var headMat = Matrix4x4.CreateRotationX(headPitch)
                      * Matrix4x4.CreateRotationY(headYaw)
                      * Matrix4x4.CreateTranslation(0f, 24f, 0f)
                      * rootTranslate;
        RenderBox(skin, false, BodyPartKind.Head, hasCape, 8, 8, 8, 0, 0, new Vector3(0, 4, 0), 0f, headMat, rotWorld, cameraDist, targetY, focal, centerX, centerY);
        RenderBox(skin, true, BodyPartKind.Head, hasCape, 8, 8, 8, 32, 0, new Vector3(0, 4, 0), 0.5f, headMat, rotWorld, cameraDist, targetY, focal, centerX, centerY);

        // Torso + Jacket Overlay (+0.25 inflate)
        var torsoMat = Matrix4x4.CreateTranslation(0f, 18f, 0f) * rootTranslate;
        RenderBox(skin, false, BodyPartKind.Torso, hasCape, 8, 12, 4, 16, 16, Vector3.Zero, 0f, torsoMat, rotWorld, cameraDist, targetY, focal, centerX, centerY);
        RenderBox(skin, true, BodyPartKind.Torso, hasCape, 8, 12, 4, 16, 32, Vector3.Zero, 0.25f, torsoMat, rotWorld, cameraDist, targetY, focal, centerX, centerY);

        // Arms (Classic 4px or Slim 3px) + Sleeves Overlay
        var armW = isSlim ? 3 : 4;
        var armPivotX = isSlim ? 5.5f : 6f;

        // Right arm (-X in character space)
        var rightArmMat = Matrix4x4.CreateRotationZ(-armOut)
                          * Matrix4x4.CreateRotationX(armSwing)
                          * Matrix4x4.CreateTranslation(-armPivotX, 22f, 0f)
                          * rootTranslate;
        RenderBox(skin, false, BodyPartKind.RightArm, hasCape, armW, 12, 4, 40, 16, new Vector3(0, -4, 0), 0f, rightArmMat, rotWorld, cameraDist, targetY, focal, centerX, centerY);
        RenderBox(skin, true, BodyPartKind.RightArm, hasCape, armW, 12, 4, 40, 32, new Vector3(0, -4, 0), 0.25f, rightArmMat, rotWorld, cameraDist, targetY, focal, centerX, centerY);

        // Left arm (+X in character space)
        var leftArmMat = Matrix4x4.CreateRotationZ(armOut)
                         * Matrix4x4.CreateRotationX(-armSwing)
                         * Matrix4x4.CreateTranslation(armPivotX, 22f, 0f)
                         * rootTranslate;
        RenderBox(skin, false, BodyPartKind.LeftArm, hasCape, armW, 12, 4, 32, 48, new Vector3(0, -4, 0), 0f, leftArmMat, rotWorld, cameraDist, targetY, focal, centerX, centerY);
        RenderBox(skin, true, BodyPartKind.LeftArm, hasCape, armW, 12, 4, 48, 48, new Vector3(0, -4, 0), 0.25f, leftArmMat, rotWorld, cameraDist, targetY, focal, centerX, centerY);

        // Legs + Pants Overlays
        var rightLegMat = Matrix4x4.CreateRotationX(legSwing)
                          * Matrix4x4.CreateTranslation(-2f, 12f, 0f)
                          * rootTranslate;
        RenderBox(skin, false, BodyPartKind.RightLeg, hasCape, 4, 12, 4, 0, 16, new Vector3(0, -6, 0), 0f, rightLegMat, rotWorld, cameraDist, targetY, focal, centerX, centerY);
        RenderBox(skin, true, BodyPartKind.RightLeg, hasCape, 4, 12, 4, 0, 32, new Vector3(0, -6, 0), 0.25f, rightLegMat, rotWorld, cameraDist, targetY, focal, centerX, centerY);

        var leftLegMat = Matrix4x4.CreateRotationX(-legSwing)
                         * Matrix4x4.CreateTranslation(2f, 12f, 0f)
                         * rootTranslate;
        RenderBox(skin, false, BodyPartKind.LeftLeg, hasCape, 4, 12, 4, 16, 48, new Vector3(0, -6, 0), 0f, leftLegMat, rotWorld, cameraDist, targetY, focal, centerX, centerY);
        RenderBox(skin, true, BodyPartKind.LeftLeg, hasCape, 4, 12, 4, 0, 48, new Vector3(0, -6, 0), 0.25f, leftLegMat, rotWorld, cameraDist, targetY, focal, centerX, centerY);

        // Optional Cape behind the back with resting tilt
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

    private void EnsureBuffers(int outWidth, int outHeight, int ssaaScale)
    {
        if (_outWidth == outWidth && _outHeight == outHeight && _ssaaScale == ssaaScale && _bitmap is not null)
            return;

        _outWidth = outWidth;
        _outHeight = outHeight;
        _ssaaScale = ssaaScale;
        _width = outWidth * ssaaScale;
        _height = outHeight * ssaaScale;
        _fullClearPending = true;
        var neededPixels = _width * _height;

        // Reuse existing or shared pooled buffers when resizing within capacity (or shrink if >2x oversized)
        if (_colorBuffer.Length < neededPixels || _colorBuffer.Length > neededPixels * 2)
        {
            var pooledColor = Interlocked.Exchange(ref _sharedColorPool, null);
            var pooledDepth = Interlocked.Exchange(ref _sharedDepthPool, null);

            if (pooledColor is not null && pooledColor.Length >= neededPixels && pooledColor.Length <= neededPixels * 2 &&
                pooledDepth is not null && pooledDepth.Length >= neededPixels && pooledDepth.Length <= neededPixels * 2)
            {
                _colorBuffer = pooledColor;
                _depthBuffer = pooledDepth;
            }
            else
            {
                _colorBuffer = new int[neededPixels];
                _depthBuffer = new ushort[neededPixels];
            }
        }

        if (_downsampledRow.Length < outWidth || _downsampledRow.Length > outWidth * 2)
            _downsampledRow = new int[outWidth];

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

        if (minY < _curMinY) _curMinY = minY;
        if (maxY > _curMaxY) _curMaxY = maxY;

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
        BodyPartKind partKind,
        bool hasCape,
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
            texture, isOverlay, partKind, hasCape,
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
            capeTexture, false, BodyPartKind.Cape, true,
            localCenter, hx, hy, hz,
            0, 0, texW, texH, texD,
            1f / 64f, 1f / 32f,
            partMatrix, rotWorld, cameraDist, targetY, focal, cx, cy,
            isCape: true);
    }

    private void RenderCuboidInternal(
        PixelTexture texture,
        bool isOverlay,
        BodyPartKind partKind,
        bool hasCape,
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
            var facingCam = Vector3.Dot(wn, toCamera);
            if (!isOverlay && facingCam <= 0f)
                continue;

            var viewDir = Vector3.Normalize(toCamera);
            var ndv = MathF.Abs(Vector3.Dot(wn, viewDir));

            // Studio 3-point lighting with warm key, cool shadow fill, and subtle silhouette rim
            var key = MathF.Max(0f, Vector3.Dot(wn, LightDir));
            var fill = MathF.Max(0f, Vector3.Dot(wn, FillLightDir));
            var rim = MathF.Pow(Math.Clamp(1f - ndv, 0f, 1f), 2.4f) * (0.10f + 0.08f * MathF.Max(0f, wn.Y + 0.35f));

            // Deep underside occlusion (chin bottom, arm/leg soles) vs bright top/front contrast
            var hemi = 0.52f + 0.14f * Math.Clamp(wn.Y, -1f, 1f);
            var baseLight = hemi + key * 0.62f + fill * 0.15f + rim;
            if (isOverlay)
                baseLight = facingCam < 0f ? baseLight * 0.66f : baseLight * 1.04f;

            // Subtle warm-key / cool-shadow temperature shift for richer 3D contrast on dark skins
            var shadeR = baseLight * (0.955f + key * 0.070f);
            var shadeG = baseLight * (0.985f + key * 0.025f);
            var shadeB = baseLight * (1.050f - key * 0.065f);

            var ao0 = ComputeVertexAo(partKind, face.V0, c, hx, hy, hz, face.Normal, hasCape, isOverlay);
            var ao1 = ComputeVertexAo(partKind, face.V1, c, hx, hy, hz, face.Normal, hasCape, isOverlay);
            var ao2 = ComputeVertexAo(partKind, face.V2, c, hx, hy, hz, face.Normal, hasCape, isOverlay);
            var ao3 = ComputeVertexAo(partKind, face.V3, c, hx, hy, hz, face.Normal, hasCape, isOverlay);

            var sv0 = Project(mv0, face.U0, face.V0Tex, ao0, cameraDist, focal, cx, cy);
            var sv1 = Project(mv1, face.U1, face.V0Tex, ao1, cameraDist, focal, cx, cy);
            var sv2 = Project(mv2, face.U1, face.V1Tex, ao2, cameraDist, focal, cx, cy);
            var sv3 = Project(mv3, face.U0, face.V1Tex, ao3, cameraDist, focal, cx, cy);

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

            RasterizeTriangle(sv0, sv1, sv2, texture, isOverlay, shadeR, shadeG, shadeB, minTx, maxTx, minTy, maxTy);
            RasterizeTriangle(sv0, sv2, sv3, texture, isOverlay, shadeR, shadeG, shadeB, minTx, maxTx, minTy, maxTy);
        }
    }

    private static float ComputeVertexAo(
        BodyPartKind part,
        Vector3 v,
        Vector3 c,
        float hx,
        float hy,
        float hz,
        Vector3 localNormal,
        bool hasCape,
        bool isOverlay)
    {
        // Normalized local position inside cuboid in [-1, +1]
        var nx = hx > 0.01f ? (v.X - c.X) / hx : 0f;
        var ny = hy > 0.01f ? (v.Y - c.Y) / hy : 0f;
        var nz = hz > 0.01f ? (v.Z - c.Z) / hz : 0f;

        var ao = 1f;
        switch (part)
        {
            case BodyPartKind.Head:
                // Subtle chin underside / collar darkening
                if (localNormal.Y < -0.5f)
                    ao *= 0.80f;
                else if (ny < -0.5f)
                    ao *= 0.94f;
                break;

            case BodyPartKind.Torso:
                // Cast shadow directly beneath overhanging 8x8x8 head/chin
                if (ny > 0.5f)
                    ao *= 0.62f;
                // Armpit contact shadows along left/right torso seams
                if (MathF.Abs(nx) > 0.5f)
                    ao *= ny > 0.5f ? 0.80f : 0.89f;
                // Soft back shadow behind equipped cape
                if (hasCape && nz < -0.5f)
                    ao *= 0.78f;
                break;

            case BodyPartKind.RightArm:
                // Inner arm face (+X faces torso): deep armpit crevice near shoulder, softer near wrist
                if (nx > 0.5f)
                    ao *= ny > 0.5f ? 0.62f : 0.82f;
                else if (ny > 0.5f && localNormal.Y < 0.5f)
                    ao *= 0.92f;
                break;

            case BodyPartKind.LeftArm:
                // Inner arm face (-X faces torso)
                if (nx < -0.5f)
                    ao *= ny > 0.5f ? 0.62f : 0.82f;
                else if (ny > 0.5f && localNormal.Y < 0.5f)
                    ao *= 0.92f;
                break;

            case BodyPartKind.RightLeg:
                // Waist/jacket-hem shadow at top + inner leg separation (+X)
                if (ny > 0.5f)
                    ao *= 0.72f;
                if (nx > 0.5f)
                    ao *= 0.74f;
                break;

            case BodyPartKind.LeftLeg:
                // Waist/jacket-hem shadow at top + inner leg separation (-X)
                if (ny > 0.5f)
                    ao *= 0.72f;
                if (nx < -0.5f)
                    ao *= 0.74f;
                break;

            case BodyPartKind.Cape:
                if (ny > 0.5f)
                    ao *= 0.82f;
                break;
        }

        // Slightly softer AO on outer 3D overlay layer so sleeves/hair/coat lapels stand proud
        if (isOverlay && ao < 1f)
            ao = 1f - (1f - ao) * 0.78f;

        return ao;
    }

    private static ScreenVertex Project(Vector3 mv, float u, float v, float ao, float cameraDist, float focal, float cx, float cy)
    {
        var z = cameraDist - mv.Z;
        if (z <= 0.5f)
            return new ScreenVertex(0, 0, -1f, 0, 0, 1f);

        var invZ = 1f / z;
        var sx = cx + mv.X * focal * invZ;
        var sy = cy - mv.Y * focal * invZ;
        return new ScreenVertex(sx, sy, invZ, u * invZ, v * invZ, ao * invZ);
    }

    private void RasterizeTriangle(
        in ScreenVertex a,
        in ScreenVertex b,
        in ScreenVertex c,
        PixelTexture texture,
        bool alphaCutout,
        float shadeR,
        float shadeG,
        float shadeB,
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

        if (minY < _curMinY) _curMinY = minY;
        if (maxY > _curMaxY) _curMaxY = maxY;

        var area = EdgeFunction(a.X, a.Y, b.X, b.Y, c.X, c.Y);
        if (MathF.Abs(area) < 1e-4f)
            return;

        var invArea = 1f / area;
        var texW = texture.Width;
        var texH = texture.Height;
        var texPixels = texture.Pixels;
        var colorBuf = _colorBuffer;
        var depthBuf = _depthBuffer;
        var bufWidth = _width;

        var dx01 = b.X - a.X;
        var dy01 = b.Y - a.Y;
        var dx12 = c.X - b.X;
        var dy12 = c.Y - b.Y;
        var dx20 = a.X - c.X;
        var dy20 = a.Y - c.Y;
        var positiveArea = area > 0f;

        for (var y = minY; y <= maxY; y++)
        {
            var py = y + 0.5f;
            var rowOffset = y * bufWidth;

            for (var x = minX; x <= maxX; x++)
            {
                var px = x + 0.5f;

                var w0 = (px - b.X) * dy12 - (py - b.Y) * dx12;
                var w1 = (px - c.X) * dy20 - (py - c.Y) * dx20;
                var w2 = (px - a.X) * dy01 - (py - a.Y) * dx01;

                if (positiveArea)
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
                var depthRaw = (int)(invZ * 1800000f);
                var depthKey = depthRaw <= 1 ? (ushort)1 : (depthRaw >= 65535 ? (ushort)65535 : (ushort)depthRaw);
                var idx = rowOffset + x;
                if (depthKey <= depthBuf[idx])
                    continue;

                var z = 1f / invZ;
                var u = (w0 * a.UOverZ + w1 * b.UOverZ + w2 * c.UOverZ) * z;
                var v = (w0 * a.VOverZ + w1 * b.VOverZ + w2 * c.VOverZ) * z;
                var ao = (w0 * a.AoOverZ + w1 * b.AoOverZ + w2 * c.AoOverZ) * z;

                var rawTx = (int)(u * texW);
                var tx = rawTx < minTx ? minTx : (rawTx > maxTx ? maxTx : rawTx);
                var rawTy = (int)(v * texH);
                var ty = rawTy < minTy ? minTy : (rawTy > maxTy ? maxTy : rawTy);
                var texel = texPixels[ty * texW + tx];

                var alpha = (texel >> 24) & 0xFF;
                if (alphaCutout && alpha < 16)
                    continue;

                var r = Math.Clamp((int)(((texel >> 16) & 0xFF) * shadeR * ao), 4, 255);
                var g = Math.Clamp((int)(((texel >> 8) & 0xFF) * shadeG * ao), 4, 255);
                var bl = Math.Clamp((int)((texel & 0xFF) * shadeB * ao), 4, 255);

                if (alphaCutout && alpha < 255)
                {
                    var dst = unchecked((uint)colorBuf[idx]);
                    var da = (dst >> 24) & 0xFF;
                    var invA = 255u - alpha;
                    var outR = (uint)((r * (int)alpha + (int)((dst >> 16) & 0xFF) * (int)invA) / 255);
                    var outG = (uint)((g * (int)alpha + (int)((dst >> 8) & 0xFF) * (int)invA) / 255);
                    var outB = (uint)((bl * (int)alpha + (int)(dst & 0xFF) * (int)invA) / 255);
                    var outA = Math.Min(255u, alpha + (da * invA) / 255u);
                    colorBuf[idx] = unchecked((int)((outA << 24) | (outR << 16) | (outG << 8) | outB));
                    if (da == 0)
                        depthBuf[idx] = depthKey;
                }
                else
                {
                    depthBuf[idx] = depthKey;
                    colorBuf[idx] = unchecked((int)(0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | (uint)bl));
                }
            }
        }
    }

    private static float EdgeFunction(float ax, float ay, float bx, float by, float cx, float cy) =>
        (cx - ax) * (by - ay) - (cy - ay) * (bx - ax);

    private void CopyBufferToBitmap()
    {
        if (_bitmap is null) return;

        var dirtyTop = Math.Min(_prevMinY, _curMinY);
        var dirtyBottom = Math.Max(_prevMaxY, _curMaxY);
        _prevMinY = _curMinY;
        _prevMaxY = _curMaxY;

        if (dirtyBottom < dirtyTop)
            return;

        using var fb = _bitmap.Lock();
        var colorBuf = _colorBuffer;

        if (_ssaaScale == 1)
        {
            var yStart = Math.Clamp(dirtyTop, 0, _outHeight - 1);
            var yEnd = Math.Clamp(dirtyBottom, 0, _outHeight - 1);
            for (var y = yStart; y <= yEnd; y++)
            {
                var dst = IntPtr.Add(fb.Address, y * fb.RowBytes);
                Marshal.Copy(colorBuf, y * _outWidth, dst, _outWidth);
            }
            return;
        }

        var outYStart = Math.Clamp((dirtyTop >> 1) - 1, 0, _outHeight - 1);
        var outYEnd = Math.Clamp((dirtyBottom >> 1) + 1, 0, _outHeight - 1);
        var downRow = _downsampledRow;
        var bufWidth = _width;

        for (var y = outYStart; y <= outYEnd; y++)
        {
            var r0 = (y * 2) * bufWidth;
            var r1 = r0 + bufWidth;

            for (var x = 0; x < _outWidth; x++)
            {
                var sx = x * 2;
                var p0 = unchecked((uint)colorBuf[r0 + sx]);
                var p1 = unchecked((uint)colorBuf[r0 + sx + 1]);
                var p2 = unchecked((uint)colorBuf[r1 + sx]);
                var p3 = unchecked((uint)colorBuf[r1 + sx + 1]);

                if ((p0 | p1 | p2 | p3) == 0u)
                {
                    downRow[x] = 0;
                    continue;
                }

                var a = (((p0 >> 24) & 0xFF) + ((p1 >> 24) & 0xFF) + ((p2 >> 24) & 0xFF) + ((p3 >> 24) & 0xFF)) >> 2;
                if (a == 0)
                {
                    downRow[x] = 0;
                    continue;
                }

                // Buffer already stores premultiplied BGRA (opaque pixels or black ground shadow)
                var r = (((p0 >> 16) & 0xFF) + ((p1 >> 16) & 0xFF) + ((p2 >> 16) & 0xFF) + ((p3 >> 16) & 0xFF)) >> 2;
                var g = (((p0 >> 8) & 0xFF) + ((p1 >> 8) & 0xFF) + ((p2 >> 8) & 0xFF) + ((p3 >> 8) & 0xFF)) >> 2;
                var b = ((p0 & 0xFF) + (p1 & 0xFF) + (p2 & 0xFF) + (p3 & 0xFF)) >> 2;
                downRow[x] = unchecked((int)((a << 24) | (r << 16) | (g << 8) | b));
            }

            var dst = IntPtr.Add(fb.Address, y * fb.RowBytes);
            Marshal.Copy(downRow, 0, dst, _outWidth);
        }
    }

    public void Dispose() => Dispose(returnToPool: true);

    public void Dispose(bool returnToPool)
    {
        _bitmap?.Dispose();
        _bitmap = null;
        // Return viewport-sized buffers to single-slot cache to prevent LOH churn on Home <-> Skins switches
        if (returnToPool && _colorBuffer.Length >= 150_000 && _colorBuffer.Length == _depthBuffer.Length)
        {
            Interlocked.Exchange(ref _sharedColorPool, _colorBuffer);
            Interlocked.Exchange(ref _sharedDepthPool, _depthBuffer);
        }
        _colorBuffer = [];
        _depthBuffer = [];
        _downsampledRow = [];
        _outWidth = 0;
        _outHeight = 0;
        _width = 0;
        _height = 0;
        _prevMinY = 0;
        _prevMaxY = -1;
        _fullClearPending = true;
    }

    public static WriteableBitmap RenderFullBodyThumbnail(
        PixelTexture skin,
        PixelTexture? cape,
        bool isSlim,
        int width = 150,
        int height = 184)
    {
        var renderer = new MinecraftCharacterRenderer();
        try
        {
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

            // Detach ownership so caller owns the WriteableBitmap
            renderer._bitmap = null;
            return bmp;
        }
        finally
        {
            renderer.Dispose();
        }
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
            var shade = 0.56f + ndl * 0.50f;

            var sv0 = Project(mv0, face.U0, face.V0Tex, 1f, cameraDist, focal, cx, cy);
            var sv1 = Project(mv1, face.U1, face.V0Tex, 1f, cameraDist, focal, cx, cy);
            var sv2 = Project(mv2, face.U1, face.V1Tex, 1f, cameraDist, focal, cx, cy);
            var sv3 = Project(mv3, face.U0, face.V1Tex, 1f, cameraDist, focal, cx, cy);

            if (sv0.InvZ <= 0f || sv1.InvZ <= 0f || sv2.InvZ <= 0f || sv3.InvZ <= 0f) continue;
            var tMinTx = Math.Clamp((int)MathF.Floor(MathF.Min(face.U0, face.U1) * tileTex.Width + 1e-4f), 0, tileTex.Width - 1);
            var tMaxTx = Math.Clamp((int)MathF.Ceiling(MathF.Max(face.U0, face.U1) * tileTex.Width - 1e-4f) - 1, tMinTx, tileTex.Width - 1);
            var tMinTy = Math.Clamp((int)MathF.Floor(MathF.Min(face.V0Tex, face.V1Tex) * tileTex.Height + 1e-4f), 0, tileTex.Height - 1);
            var tMaxTy = Math.Clamp((int)MathF.Ceiling(MathF.Max(face.V0Tex, face.V1Tex) * tileTex.Height - 1e-4f) - 1, tMinTy, tileTex.Height - 1);
            RasterizeTriangle(sv0, sv1, sv2, tileTex, false, shade, shade, shade, tMinTx, tMaxTx, tMinTy, tMaxTy);
            RasterizeTriangle(sv0, sv2, sv3, tileTex, false, shade, shade, shade, tMinTx, tMaxTx, tMinTy, tMaxTy);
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
