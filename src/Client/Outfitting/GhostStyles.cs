using Barotrauma;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace ShipOutfitting.Outfitting;

/// <summary>
/// Ways to draw the "old" position of an item that's being moved / changed (it must read clearly as "not the current
/// one"). The style in use is Current (picked by the user 2026-12-01 from a side-by-side comparison window, since removed);
/// the others are kept so it can be changed in one place.
///
/// Uses only shaders the game already loads:
///  - GameScreen.BlueprintEffect: the status monitor's blueprint shader (needs the texture size as parameters).
///  - LightManager.SolidColorEffect: "SolidVertexColor" = flat silhouette in the draw colour;
///    "SolidColorBlur" = the soft glow the game uses for item highlights (needs "color" + "blurDistance").
/// Each draw ends the current (GUI) sprite batch, draws with the effect, and restarts the GUI batch.
/// </summary>
internal static class GhostStyles
{
    public enum Style { Outline, FadedSprite, FadedBlue, SilhouetteDark, SilhouetteBlue, BlueprintDim, Blueprint, Glow }

    /// <summary>The style used for old positions in the Outfitting window.</summary>
    public static Style Current { get; } = Style.SilhouetteDark; // picked by the user (2026-12-01)

    private static readonly Color Blue = new Color(120, 200, 255);

    /// <summary>
    /// Draws a prefab's ghost at a screen position in the given style. Assumes it's called inside the GUI sprite batch
    /// (Deferred), which is restarted afterwards when a shader is used. "Outline only" draws nothing here (the caller
    /// draws the outline).
    /// </summary>
    public static void Draw(SpriteBatch spriteBatch, Style style, ItemPrefab prefab, Vector2 screen, float ppu, float itemScale,
        bool flipX = false, float rotationRad = 0f)
    {
        switch (style)
        {
            case Style.Outline:
                return;
            case Style.FadedSprite:
                OutfittingSpatial.DrawPrefabLayers(spriteBatch, prefab, screen, ppu, itemScale, Color.White * 0.18f, baseDepth: null, flipX, rotationRad);
                return;
            case Style.FadedBlue:
                OutfittingSpatial.DrawPrefabLayers(spriteBatch, prefab, screen, ppu, itemScale, Blue * 0.22f, baseDepth: null, flipX, rotationRad);
                return;
        }

        Effect? effect = style switch
        {
            Style.Blueprint or Style.BlueprintDim => GameMain.GameScreen?.BlueprintEffect,
            _ => GameMain.LightManager?.SolidColorEffect
        };
        if (effect == null || prefab.Sprite?.Texture is not { } tex)
        {
            // shader not available: fall back to a faint copy
            OutfittingSpatial.DrawPrefabLayers(spriteBatch, prefab, screen, ppu, itemScale, Blue * 0.22f, baseDepth: null, flipX, rotationRad);
            return;
        }

        RasterizerState prevRasterizer = spriteBatch.GraphicsDevice.RasterizerState;
        EffectTechnique? prevTechnique = effect.CurrentTechnique;
        spriteBatch.End();
        try
        {
            BlendState blend = BlendState.NonPremultiplied;
            Color color;
            switch (style)
            {
                case Style.Blueprint:
                case Style.BlueprintDim:
                    effect.Parameters["width"]?.SetValue((float)tex.Width);
                    effect.Parameters["height"]?.SetValue((float)tex.Height);
                    color = Blue * (style == Style.Blueprint ? 0.8f : 0.3f);
                    break;
                case Style.SilhouetteDark:
                case Style.SilhouetteBlue:
                    effect.CurrentTechnique = effect.Techniques["SolidVertexColor"] ?? effect.CurrentTechnique;
                    color = style == Style.SilhouetteDark ? Color.Black * 0.45f : new Color(40, 90, 150) * 0.4f;
                    break;
                default: // Glow
                    effect.CurrentTechnique = effect.Techniques["SolidColorBlur"] ?? effect.CurrentTechnique;
                    effect.Parameters["color"]?.SetValue((Blue * 0.5f).ToVector4());
                    effect.Parameters["blurDistance"]?.SetValue(0.005f);
                    blend = BlendState.Additive;
                    color = Color.White;
                    break;
            }
            effect.CurrentTechnique?.Passes[0].Apply();
            spriteBatch.Begin(SpriteSortMode.Deferred, blend, GUI.SamplerState, effect: effect, rasterizerState: GameMain.ScissorTestEnable);
            OutfittingSpatial.DrawPrefabLayers(spriteBatch, prefab, screen, ppu, itemScale, color, baseDepth: null, flipX, rotationRad);
            spriteBatch.End();
        }
        finally
        {
            if (prevTechnique != null) { effect.CurrentTechnique = prevTechnique; } // shared effect: leave it as found
            spriteBatch.Begin(SpriteSortMode.Deferred, samplerState: GUI.SamplerState, rasterizerState: prevRasterizer);
        }
    }
}
