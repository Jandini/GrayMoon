// Branch Activity: draws the DrawList of activity-scene.js with WebGL 2, without a library, and says how everything looks. Registered for activity-host.js:
//   activity.renderer = { create(), theme(readToken, choice) }
//   create()                  { init(container, theme, askForFrame), place(container), resize(width, height, dpr), setLook(theme), draw(drawList, transform, stars, area), dispose() }
//   theme(readToken, choice)  the look as plain data, from the CSS variables of the page only. One entry for each name in the lists of styles of activity-scene.js.
//                             `choice` can be left out. With { stars: true } the background is that of the night, and the look has the colors of the stars and the shade
//
// Every kind of mark is one instanced draw call. Its buffer is written only when the version of the DrawList changes; only the pulses are written in each
// frame. Positions stay in world units and the shaders move them, so a pan or a zoom costs a few numbers.
//
// Text is prepared for some milliseconds in each frame, because a screen full of new Chinese names takes longer than a frame. A name that is not ready is
// left out, and `draw` returns true: it wants to be called again in the next frame.
//
// `setLook` changes colors only: both looks have the same font, sizes and widths, so the buffers and the texts on the graphics card stay, and no name goes for a moment.
// `stars` is the sky of activity-sky.js or null. It is drawn when the look has stars too, behind everything else, as one draw call of points: a pixel without a star
// costs nothing. Its program is made when it is needed for the first time, so a map without stars never has it. A sky changes nothing in what `draw` returns.
//
// `place` moves the canvas to another element. The context and everything on the graphics card stay.
//
// `area` is null, or the part of the canvas that is free when the canvas is larger than the map (theatre mode): { x, y, width, height, clip: { left, top, right, bottom }, free },
// in pixels of the page, from the top left corner of the canvas. `transform` begins at x, y, and the stars have their middle in the middle of the free area. The marks are
// cut at `clip`; the background and the stars are everywhere. Left of `free` lies the panel: there the marks have less light, by `shade` of the look, and there are no names. 0 is no panel.
//
// The browser can take the graphics context away (driver update, sleep, too many pages) and give it back: then everything is built again. When it does
// not come back, `draw` fails, and the host shows the error with "Try again". The map can be at rest then, so `askForFrame` asks for one `draw` in both cases.
// `dispose` can be called at any time, also after a failed `init`.
(function () {
    'use strict';
    const activity = window.grayMoonActivity = window.grayMoonActivity || {};

    const NODE_STYLES = 40, FEW_STYLES = 8, SEGMENTS = 48, RING_SEGMENTS = 64; // room for styles in the shaders; pieces of a curve and of a ring
    const LETTER_CELL = 64, LETTER_CAPITAL = 32, LETTER_REACH = 4, LETTER_FINE = 3; // the texture of the letters in its own pixels: a cell, a capital, how far from an edge it knows the distance; and how much finer it is drawn first
    const FIRST_ATLAS = 256, GOOD_ATLAS = 1024, LAST_ATLAS = 4096, MOST_LAYOUTS = 5000, SLICE_MS = 6, LOST_MS = 10000;

    // The signs in the dots by number: none, then the net states added, modified, deleted, the same again, came and went; and, for a file that is there and not
    // the same, how it came to be what it is: renamed, copied, type changed; the last one is an uncommitted conflict. They are the letters of the Changes tree, as in BranchActivityText.LetterOfNet.
    const LETTERS = ['', 'A', 'M', 'D', '=', 'X', 'R', 'C', 'T', 'U'];
    const FIRST_SIGN = 5; // nodes.sign 1 is LETTERS[6]
    const RENAMED = 38; // the look after those of the scene: a renamed file has its own color, as in the Changes tree, and a copied one is as a modified one
    const CONFLICT = 39; // the last look: the color of a deleted file, and full, because the file is there

    const STARS = 2200, STARS_SEED = 20261230; // how many there are in a tile, and what their places come from: they are the same every time

    // Text whose characters stand side by side, each by itself. Any other (marks, joiners, right to left) is drawn in one piece, by the text engine of the browser.
    const SIMPLE = /^[ -\u02af\u0370-\u0482\u048a-\u052f\u2010-\u2027\u2423\u3001-\u3029\u3041-\u3096\u30a1-\u30fe\u4e00-\u9fff\uac00-\ud7a3\ufffd]*$/;

    // The look.

    function theme(readToken, choice) {
        function token(name) {
            const text = readToken(name).trim(), hex = /^#([0-9a-f]{6})$/i.exec(text);
            if (!hex) throw new Error('The map needs ' + name + ' as #rrggbb, not "' + text + '".');
            const v = parseInt(hex[1], 16);
            return [v >> 16, (v >> 8) & 255, v & 255];
        }
        function paint(color, alpha) { return color.map(function (c) { return c / 255; }).concat(alpha); }
        function mix(a, b, share) { return a.map(function (c, i) { return c + (b[i] - c) * share; }); }
        function look(fill, stroke, width, letter) { return { fill: fill, stroke: stroke, width: width, letter: letter || 0 }; }

        const hasStars = !!choice && choice.stars === true;
        const back = token(hasStars ? '--activity-sky-back' : '--bg-primary'), card = token(hasStars ? '--activity-sky-card' : '--bg-secondary'), border = token('--border-light'), text = token('--text-primary'), quiet = token('--text-secondary');
        const info = token('--info'), warning = token('--warning'), error = token('--error'), accent = token('--accent-blue-hover');
        // The order of the net states, in the colors of the Changes tree. A file that is the same again, or came and went, is as quiet as one that nobody
        // touched; its sign tells it.
        const changes = [quiet, token('--success'), warning, error, quiet, quiet];
        // A repository itself has no kind of change. While its commit is shown it is brighter.
        const [repository, active] = [0.5, 0.64].map(function (share) { const c = paint(mix(back, text, share), 1); return look(c, c, 1); });
        // A folder is filled and quiet, a file has a ring and its letter: so they are not taken for each other.
        const folder = changes.map(function (c, i) { return i ? look(paint(mix(card, c, 0.42), 1), paint(mix(card, c, 0.42), 1), 1) : look(paint(card, 1), paint(border, 0.9), 1.25); });
        // A dot that is too small for its letter: what is gone is hollow, so that it can be told without color.
        const file = changes.map(function (c, i) { return i === 3 ? look(paint(mix(back, c, 0.2), 1), paint(c, 1), 1.25, i) : look(paint(c, 1), paint(c, 1), 1, i); });
        /** A dot with its letter, for the color of its kind. The gray one has no tint: it would only make the letter harder to read. */
        function withLetter(c) { return { fill: paint(c === quiet ? back : mix(back, c, 0.12), 1), stroke: paint(c, 1), width: 1.1, color: paint(c, 1) }; }
        const aggregate = changes.map(function (c) { return look(paint(mix(back, c, 0.55), 1), paint(c, 0.8), 1); });
        // The mark that stands for a live file is that file as far as anyone can see: the full color.
        const live = changes.map(function (c) { return look(paint(c, 1), paint(c, 1), 1); });
        const areas = [[border, 0.35], [accent, 0.8], [warning, 0.5], [error, 0.7], [border, 0.6], [border, 0.2], [warning, 0.8]].map(function (a) { return look(paint(card, hasStars ? 0.32 : 0.6), paint(a[0], a[1]), 1); });
        return {
            stars: hasStars ? { cool: paint(token('--activity-star-cool'), 1), warm: paint(token('--activity-star-warm'), 1) } : null, // both ends of their colors, with white between them
            // Under the panel. light: how much of a mark is left. The soft edge begins `inside` pixels left of the free area, where the text of the panel ends (branch-activity.css), and is `width` wide.
            shade: hasStars ? { light: 0.35, inside: 15, width: 48 } : null,
            background: paint(back, 1), font: '"Segoe UI", system-ui, sans-serif',
            nodes: changes.map(function () { return repository; }).concat(folder, file, aggregate, live, areas, active), renamed: look(paint(info, 1), paint(info, 1), 1), conflict: look(paint(error, 1), paint(error, 1), 1),
            // from: the radius of a dot, in device pixels, from which on it has its letter. Over the pixel below that the dot becomes a ring. height: of a capital, as a part of the dot.
            // eye: the middle of the ink is not the middle for the eye when a letter is heavy on one side; it is moved so much, in parts of its height, right and down. looks: by LETTERS. dashes: how many the ring of a new file has, and which part of the way they are.
            letters: { from: 8, height: 0.42, dashes: [6, 0.62], weight: 600, eye: { A: [0, -0.04], D: [0.03, 0], R: [0.02, 0], T: [0, 0.04] }, looks: [withLetter(quiet)].concat(changes.slice(1).concat([info, warning, warning, error]).map(withLetter)) },
            heat: { colors: changes.map(function (c) { return paint(c, 1); }), alpha: [0, 0.1, 0.18, 0.28, 0.4], radius: 1.55 },
            // arrow: its length in pixels; back: how far before the end of the curve its tip is, in the world
            edges: [{ color: paint(border, 1), width: 1.2 }, { color: paint(border, 1), width: 0.8 }, { color: paint(quiet, 1), width: 1.3, arrow: 7, back: 0 }, { color: paint(quiet, 1), width: 1, arrow: 6, back: 14 }, { color: paint(warning, 1), width: 1.3, arrow: 7, back: 0 }, { color: paint(info, 1), width: 1.3, arrow: 7, back: 0 }],
            // Found: the blue of what is active, gold is lost among modified files. A selected file or folder: light, for the same reason, and its name is gold. A selected
            // repository has no ring: its own circle, its arrows and its name are gold, with the lines that the shown commit has in blue. Fresh: thin and light.
            rings: [{ color: paint(info, 1), width: 2 }, { color: paint(text, 1), width: 2 }, { color: paint(text, 1), width: 1 }],
            pulses: changes.concat([info, text]).map(function (c) { return { color: paint(c, 1) }; }), // the last two: renamed and saved
            labels: [{ color: paint(text, 1), size: 13, weight: 600 }, { color: paint(quiet, 1), size: 11, weight: 400 }, { color: paint(info, 1), size: 13, weight: 600 }, { color: paint(warning, 1), size: 13, weight: 600 }],
            plate: paint(back, 0.72), firstPlate: paint(back, 0.92), // the second one below the names that go first, which can lie over other marks
            // While something is lit: how strong the rest is, by the level of activity-scene.js (which has the strengths of the marks), between the background and its own color. First what is lit itself,
            // then the other files of its repositories, then the other repositories. The last one is in the dark of Live. names: the same for text. At the third a name of
            // a repository has a contrast of 4.5 to 1 with the background, and at the last there is none.
            strengths: { marks: activity.scene.STRENGTHS, names: [1, 0.7, 0.6, 0] }
        };
    }

    // The shaders. Colors are premultiplied, lengths are device pixels unless the name says otherwise.

    const COMMON = '#version 300 es\nprecision highp float; precision highp int;\n';
    const VERTEX = COMMON + `
        layout(location=0) in vec2 aCorner;
        uniform vec3 uView; uniform vec2 uSize; uniform float uDpr;
        vec2 toScreen(vec2 p) { return p * uView.z + uView.xy; }
        vec4 toClip(vec2 s) { return vec4(s.x / uSize.x * 2.0 - 1.0, 1.0 - s.y / uSize.y * 2.0, 0.0, 1.0); }`;
    // How strong a mark is: by its level now, and by the one before while `uFade` goes from 0 to 1.
    const STRENGTH = `
        uniform vec4 uStrengths; uniform float uFade; uniform vec3 uBack;
        float strengthOf(vec2 levels) {
            float level = mix(levels.y, levels.x, uFade);
            return level < 1.0 ? mix(uStrengths.x, uStrengths.y, level) : level < 2.0 ? mix(uStrengths.y, uStrengths.z, level - 1.0) : mix(uStrengths.z, uStrengths.w, level - 2.0);
        }
        vec4 toBack(vec4 c, float strength) { return vec4(mix(uBack * c.a, c.rgb, strength), c.a); }`;
    // The last step of every mark: its light goes toward the background left of the free area. uShade: how much is left, where the soft edge begins and how wide it is, in pixels of the
    // page. The alpha stays, so a mark covers what is below it there too. With less alpha the light of marks over each other would add up, and the text of the panel could not be read.
    const SHADE = `
        uniform vec3 uShade; uniform vec3 uBack; uniform float uDpr;
        vec4 shade(vec4 c) { return vec4(mix(uBack * c.a, c.rgb, mix(uShade.x, 1.0, smoothstep(uShade.y * uDpr, (uShade.y + uShade.z) * uDpr, gl_FragCoord.x))), c.a); }`;
    // A name has the text of the panel below it there. Left of the soft edge nothing of it is left, and its plate covers nothing. Within the edge its light and its plate go up together:
    // the edge begins a little left of the free area, so where the panel ends there is already about a quarter of them, and all of them only at its end inside the free area.
    const CUT = `
        uniform vec3 uShade; uniform float uDpr;
        vec4 cut(vec4 c) { return c * smoothstep(uShade.y * uDpr, (uShade.y + uShade.z) * uDpr, gl_FragCoord.x); }`;
    const NO_SHADE = [1, -1, 1]; // the full light, with an edge left of all pixels: a width of 0 is not defined
    const CIRCLE = 'layout(location=1) in vec3 aCircle; layout(location=2) in float aAlpha; layout(location=3) in float aCode;';
    const LINE = 'layout(location=1) in vec4 aEnds; layout(location=2) in vec2 aControl; layout(location=3) in vec2 aLook; layout(location=4) in vec2 aLevels;';

    /**
     * A letter at `vPoint` from the middle of a dot, as `edge`: pixels to its edge. `unit`: pixels of the texture for one of the screen. It has the distance to the edge of the
     * letter, so a letter is as sharp as its ring at every size and place.
     */
    function letterCode(radius, height, sign) {
        return `float unit = uLetterField.y / (2.0 * ${radius} * ${height});
                    vec2 p = vPoint * unit + uLetterField.x * 0.5;
                    float edge = (0.5 - texture(uLetters, (p + vec2(float(${sign} - 1) * uLetterField.x, 0.0)) / vec2(textureSize(uLetters, 0))).r) * 2.0 * uLetterField.z / unit;
                    if (p.x > 0.5 && p.y > 0.5 && p.x < uLetterField.x - 0.5 && p.y < uLetterField.x - 0.5)`;
    }

    const SHADERS = {
        node: [VERTEX + CIRCLE + STRENGTH + `
            layout(location=4) in vec2 aLevels; flat out float vStrength;
            uniform vec2 uShape[${NODE_STYLES}]; uniform float uHeatRadius; uniform float uLetterFrom;
            flat out float vShow; out vec2 vPoint; flat out float vRadius; flat out float vAlpha; flat out int vStyle; flat out int vKind; flat out int vNew; flat out int vHeat; flat out int vSign;
            void main() {
                int code = int(aCode + 0.5), origin = code % 8;
                vNew = code / 8 % 2; vHeat = code / 16 % 5; vStyle = code / 80;
                int net = vStyle % 6;
                bool isOther = origin == 4 || origin > 0 && (net == 1 || net == 2);
                int letter = isOther ? ${FIRST_SIGN} + origin : int(uShape[vStyle].y + 0.5);
                if (origin == 4) vStyle = ${CONFLICT}; else if (origin == 1 && isOther) vStyle = ${RENAMED}; else if (isOther) vStyle += 2 - net;
                vKind = vStyle == ${RENAMED} ? 6 : vStyle % 6;
                vRadius = aCircle.z * uView.z; vAlpha = aAlpha; vStrength = strengthOf(aLevels);
                vPoint = aCorner * ((vHeat > 0 ? vRadius * uHeatRadius : vRadius) + 1.5);
                vShow = letter > 0 ? clamp(vRadius - uLetterFrom + 1.0, 0.0, 1.0) : 0.0; vSign = vShow > 0.0 ? letter : 0;
                gl_Position = toClip(toScreen(aCircle.xy) + vPoint);
            }`, COMMON + SHADE + `
            uniform vec4 uFill[${NODE_STYLES}]; uniform vec4 uStroke[${NODE_STYLES}]; uniform vec4 uHeat[7]; uniform vec2 uShape[${NODE_STYLES}];
            uniform float uHeatAlpha[5]; uniform float uHeatRadius;
            uniform vec4 uLetterFill[${LETTERS.length}]; uniform vec4 uLetterStroke[${LETTERS.length}]; uniform vec4 uLetterColor[${LETTERS.length}]; uniform float uLetterWidth[${LETTERS.length}];
            uniform vec4 uLetterField; uniform sampler2D uLetters; flat in float vShow;
            in vec2 vPoint; flat in float vRadius; flat in float vAlpha; flat in int vStyle; flat in int vKind; flat in int vNew; flat in int vHeat; flat in int vSign; out vec4 color;
            flat in float vStrength; uniform vec2 uDashes;
            float cover(float d) { return clamp(0.5 - d, 0.0, 1.0); }
            void over(inout vec4 c, vec4 top, float a) { c = top * a + c * (1.0 - top.a * a); }
            // The ring of a new file in dashes: how much of it is there. The first one begins in the middle of a gap at the upper right.
            float dash(float d) { float part = fract((atan(vPoint.y, vPoint.x) + 0.7853982) * uDashes.x / 6.2831853); return cover((abs(part - 0.5) - uDashes.y * 0.5) * 6.2831853 * d / uDashes.x); }
            void main() {
                float d = length(vPoint); vec4 c = vec4(0.0);
                vec4 fill = uFill[vStyle], stroke = uStroke[vStyle]; float width = uShape[vStyle].x;
                if (vSign > 0) { fill = mix(fill, uLetterFill[vSign], vShow); stroke = mix(stroke, uLetterStroke[vSign], vShow); width = mix(width, uLetterWidth[vSign], vShow); }
                if (vHeat > 0) over(c, uHeat[vKind], cover(d - vRadius * uHeatRadius) * uHeatAlpha[vHeat]);
                over(c, fill, cover(d - vRadius));
                float line = min(width * uDpr, vRadius * 0.5);
                float ring = cover(d - vRadius) * cover(vRadius - line - d);
                if (vNew > 0) ring *= mix(1.0, dash(d), vShow);
                over(c, stroke, ring);
                if (vSign > 0) {
                    ${letterCode('vRadius', 'uLetterField.w', 'vSign')} over(c, uLetterColor[vSign], cover(edge - 0.1) * max(0.0, 2.0 * vShow - 1.0)); // a tenth of a pixel more than the font has, or thin strokes are faint; of the same color as the dot, so not before that is dark
                }
                color = shade(vec4(mix(uBack * c.a, c.rgb, vStrength), c.a) * vAlpha);
            }`],
        // A straight line is a curve whose control point is its middle. The corners of a head are behind those of its line, 3 further along (see `bent`).
        line: [VERTEX + LINE + STRENGTH + `
            uniform vec4 uColor[${FEW_STYLES}]; uniform float uWidth[${FEW_STYLES}]; uniform vec2 uArrow[${FEW_STYLES}];
            out float vSide; flat out float vHalf; flat out vec4 vColor;
            void main() {
                int style = int(aLook.x + 0.5); vec2 a = toScreen(aEnds.xy), b = toScreen(aEnds.zw), m = toScreen(aControl);
                float t = aCorner.x, u = 1.0 - t;
                vec2 p = u * u * a + 2.0 * u * t * m + t * t * b, along = u * (m - a) + t * (b - m);
                along = along / max(length(along), 0.0001);
                vHalf = uWidth[style] * uDpr * 0.5; vSide = aCorner.y * (vHalf + 1.0); vColor = toBack(uColor[style], strengthOf(aLevels)) * aLook.y;
                gl_Position = toClip(p + vec2(-along.y, along.x) * vSide);
                if (t > 1.5) {
                    vec2 d = normalize(aEnds.zw - aControl + vec2(0.00001)), n = vec2(-d.y, d.x), tip = toScreen(aEnds.zw - d * uArrow[style].y);
                    vHalf = 1.0; vSide = 0.0;
                    gl_Position = toClip(tip + (d * (t - 3.0) + n * aCorner.y) * uArrow[style].x * uDpr);
                }
            }`, COMMON + SHADE + `
            in float vSide; flat in float vHalf; flat in vec4 vColor; out vec4 color;
            void main() { color = shade(vColor * clamp(vHalf + 0.5 - abs(vSide), 0.0, 1.0) * min(1.0, vHalf * 2.0)); }`],
        // Only a band around the line is drawn: a ring can be larger than the canvas, and many of them at once. The corners outside have the length 2, those inside 1.
        // The straight pieces outside go around the line, so they are a little further away. The styles of the pulses follow those of the rings.
        ring: [VERTEX + CIRCLE + `
            layout(location=4) in float aWidth; uniform vec4 uColor[${2 * FEW_STYLES}]; out vec2 vPoint; flat out float vRadius; flat out float vHalf; flat out vec4 vColor;
            void main() {
                int style = int(aCode + 0.5);
                vRadius = aCircle.z * uView.z; vHalf = aWidth * uDpr * 0.5; vColor = uColor[style] * aAlpha;
                vPoint = length(aCorner) > 1.5 ? aCorner * 0.5 * (vRadius + vHalf + 1.0) * ${(1 / Math.cos(Math.PI / RING_SEGMENTS)).toFixed(6)} : aCorner * max(0.0, vRadius - vHalf - 1.0);
                gl_Position = toClip(toScreen(aCircle.xy) + vPoint);
            }`, COMMON + SHADE + `
            in vec2 vPoint; flat in float vRadius; flat in float vHalf; flat in vec4 vColor; out vec4 color;
            void main() { color = shade(vColor * clamp(vHalf + 0.5 - abs(length(vPoint) - vRadius), 0.0, 1.0)); }`],
        // A label is a plate and its pieces of text, all in one buffer, on whole device pixels. The texture is white; a sign with its own colors (emoji) is tinted.
        text: [VERTEX + STRENGTH + `
            layout(location=1) in vec2 aAnchor; layout(location=2) in vec4 aBox; layout(location=3) in vec4 aUv; layout(location=4) in float aStyle; layout(location=5) in vec2 aLevels;
            uniform vec4 uColor[${FEW_STYLES}]; out vec2 vUv; flat out vec4 vColor;
            void main() {
                vec2 q = aCorner * 0.5 + 0.5;
                vUv = aUv.xy + aUv.zw * q; vColor = toBack(uColor[int(aStyle + 0.5)], strengthOf(aLevels));
                gl_Position = toClip(floor(toScreen(aAnchor) + 0.5) + aBox.xy + aBox.zw * q);
            }`, COMMON + CUT + '\nuniform sampler2D uAtlas; in vec2 vUv; flat in vec4 vColor; out vec4 color; void main() { color = cut(vColor * texture(uAtlas, vUv)); }']
    };

    // A star is one round point. Its depth, 0 far to 1 near, moves it away from the middle and says how much of a pan it goes along with. At both ends it is dark, so none comes or goes suddenly.
    // uMid: how far that middle is from the middle of the canvas.
    const STAR = [COMMON + `
        layout(location=0) in vec4 aStar; // the place in the tile, the depth, the look
        uniform vec2 uSize; uniform vec2 uMid; uniform float uDpr; uniform float uTile; uniform vec2 uPan; uniform float uFly; uniform float uGlow; uniform vec3 uCool; uniform vec3 uWarm;
        out vec3 vColor;
        void main() {
            float z = fract(aStar.z + uFly), size = pow(aStar.w, 5.0), tint = fract(aStar.w * 37.0);
            vec2 at = (fract(aStar.xy + uPan) - 0.5) * uTile * exp2(z * 2.4);
            gl_Position = vec4((at.x + uMid.x) / uSize.x * 2.0, -(at.y + uMid.y) / uSize.y * 2.0, 0.0, 1.0);
            gl_PointSize = (2.8 + 1.8 * size) * uDpr;
            vec3 color = tint < 0.5 ? mix(uCool, vec3(1.0), tint * 2.0) : mix(vec3(1.0), uWarm, tint * 2.0 - 1.0);
            vColor = color * (0.30 + 0.45 * size) * smoothstep(0.0, 0.25, z) * (1.0 - smoothstep(0.8, 1.0, z)) * uGlow;
        }`, COMMON + `
        in vec3 vColor; out vec4 color;
        void main() { vec2 d = gl_PointCoord * 2.0 - 1.0; float light = max(0.0, 1.0 - dot(d, d)); color = vec4(vColor * light * light, 0.0); }`];

    function premultiplied(paints) {
        return new Float32Array(paints.flatMap(function (p) { return [p[0] * p[3], p[1] * p[3], p[2] * p[3], p[3]]; }));
    }
    function each(list, field) { return list.map(function (item) { return item[field]; }); }

    function create() {
        let canvas = null, gl = null, look = null, dpr = 1, high = 0, ask = null; // high: of the canvas, in pixels of the page
        let parts = null; // { programs, marks, stars, atlas, version, isReady }: what is on the graphics card; null while there is none
        let isLost = false, waiting = 0, failure = null;

        function init(container, theme, askForFrame) {
            if (typeof askForFrame !== 'function') throw new Error('The map needs askForFrame: without it a lost graphics card is not reported while the map is at rest.');
            look = theme;
            ask = askForFrame;
            canvas = document.createElement('canvas');
            canvas.style.cssText = 'display:block;position:absolute;inset:0';
            container.appendChild(canvas);
            canvas.addEventListener('webglcontextlost', onLost);
            canvas.addEventListener('webglcontextrestored', onRestored);
            gl = canvas.getContext('webgl2', { alpha: false, antialias: false, depth: false, stencil: false });
            if (!gl) throw new Error('The map needs WebGL 2, and this browser does not offer it. It is often off because hardware acceleration is turned off.');
            parts = build(gl, look);
        }

        /** A canvas is in one element only, so it leaves the one it was in. */
        function place(container) {
            if (canvas.parentNode !== container) container.appendChild(canvas);
        }

        function resize(width, height, ratio) {
            canvas.width = Math.round(width * ratio);
            canvas.height = Math.round(height * ratio);
            canvas.style.width = width + 'px';
            canvas.style.height = height + 'px';
            if (dpr !== ratio && parts && parts.atlas) { parts.atlas.dispose(); parts.atlas = null; }
            dpr = ratio;
            high = height;
        }

        function setLook(theme) {
            look = theme;
            if (parts) paint(gl, parts.programs, look); // else a card that comes back is built with it
        }

        function draw(list, transform, stars, area) {
            if (failure) throw failure;
            if (isLost) return;
            const p = parts.programs, m = parts.marks, back = look.background;
            // On whole pixels, so that a mark looks the same when the canvas begins somewhere else.
            const left = area ? Math.round(area.x * dpr) : 0, top = area ? Math.round(area.y * dpr) : 0;
            const shade = area && area.free > 0 && look.shade ? [look.shade.light, area.free - look.shade.inside, look.shade.width] : NO_SHADE;
            if (!parts.atlas) { parts.atlas = createAtlas(gl, look, dpr); parts.version = null; }
            const isNew = parts.version !== list.version;
            if (isNew) upload(list);
            if (isNew || !parts.isReady) parts.isReady = writeLabels(m.text, list.labels, isNew);
            parts.version = list.version;
            writeRings(m.pulses, list.pulses, FEW_STYLES, function (i) { return list.pulses.width[i]; });
            gl.viewport(0, 0, canvas.width, canvas.height);
            gl.clearColor(back[0], back[1], back[2], 1);
            gl.disable(gl.SCISSOR_TEST); // it would cut the background too
            gl.clear(gl.COLOR_BUFFER_BIT);
            if (stars && look.stars) drawStars(stars, area ? [left + Math.round(area.width * dpr) / 2 - canvas.width / 2, top + Math.round(area.height * dpr) / 2 - canvas.height / 2] : [0, 0]);
            if (area) cut(area.clip);
            gl.enable(gl.BLEND);
            gl.blendFunc(gl.ONE, gl.ONE_MINUS_SRC_ALPHA);
            [[p.node, m.under], [p.line, m.edges, m.curves], [p.node, m.nodes], [p.ring, m.rings, m.pulses], [p.text, m.text]].forEach(function (pass) {
                const program = pass[0];
                gl.useProgram(program.program);
                gl.uniform3f(program.at('uView'), transform.x * dpr + left, transform.y * dpr + top, transform.k * dpr);
                gl.uniform2f(program.at('uSize'), canvas.width, canvas.height);
                gl.uniform1f(program.at('uDpr'), dpr);
                gl.uniform1f(program.at('uFade'), list.fade);
                gl.uniform3f(program.at('uShade'), shade[0], shade[1], shade[2]);
                for (let i = 1; i < pass.length; i++) {
                    if (!pass[i].count) continue;
                    gl.bindVertexArray(pass[i].array);
                    gl.drawArraysInstanced(gl.TRIANGLES, 0, pass[i].corners, pass[i].count);
                }
            });
            gl.bindVertexArray(null);
            gl.disable(gl.SCISSOR_TEST);
            return !parts.isReady;
        }

        /** Nothing is drawn outside the clip from here on. The card counts from the bottom, and refuses a size below 0: a map that is scrolled out of view has no room at all. */
        function cut(clip) {
            const left = Math.round(clip.left * dpr), bottom = Math.round((high - clip.bottom) * dpr);
            gl.enable(gl.SCISSOR_TEST);
            gl.scissor(left, bottom, Math.max(0, Math.round(clip.right * dpr) - left), Math.max(0, Math.round((high - clip.top) * dpr) - bottom));
        }

        /** The light of a star is added to what is there. The marks after it set the blending that they need. */
        function drawStars(sky, middle) {
            if (!parts.stars) parts.stars = createStars(gl);
            const p = parts.stars.program, cool = look.stars.cool, warm = look.stars.warm;
            gl.enable(gl.BLEND);
            gl.blendFunc(gl.ONE, gl.ONE);
            gl.useProgram(p.program);
            gl.uniform2f(p.at('uSize'), canvas.width, canvas.height);
            gl.uniform1f(p.at('uDpr'), dpr);
            gl.uniform2f(p.at('uMid'), middle[0], middle[1]);
            gl.uniform1f(p.at('uTile'), sky.tile * dpr);
            gl.uniform2f(p.at('uPan'), sky.x, sky.y);
            gl.uniform1f(p.at('uFly'), sky.fly);
            gl.uniform1f(p.at('uGlow'), sky.glow);
            gl.uniform3f(p.at('uCool'), cool[0], cool[1], cool[2]);
            gl.uniform3f(p.at('uWarm'), warm[0], warm[1], warm[2]);
            gl.bindVertexArray(parts.stars.array);
            gl.drawArrays(gl.POINTS, 0, STARS);
        }

        function dispose() {
            if (!canvas) return;
            window.clearTimeout(waiting);
            canvas.removeEventListener('webglcontextlost', onLost);
            canvas.removeEventListener('webglcontextrestored', onRestored);
            // Frees all buffers, textures and programs at once. A page can have 16 contexts, and the garbage collector would take its time.
            const context = gl && gl.getExtension('WEBGL_lose_context');
            if (context) context.loseContext();
            canvas.width = canvas.height = 0;
            canvas.remove();
            canvas = gl = look = ask = parts = null;
        }

        function onLost(event) {
            event.preventDefault(); // otherwise it never comes back
            isLost = true;
            parts = null;
            window.clearTimeout(waiting);
            waiting = window.setTimeout(function () { fail(new Error('The browser took the graphics away from the map and did not give them back.')); }, LOST_MS);
        }

        /** The next draw tells the host. */
        function fail(error) {
            failure = error;
            ask();
        }

        function onRestored() {
            window.clearTimeout(waiting);
            isLost = false;
            failure = null;
            try { parts = build(gl, look); } catch (e) { fail(e); return; }
            ask();
        }

        // Buffers.

        function room(mark, count) {
            const floats = count * mark.stride;
            if (mark.data.length < floats) mark.data = new Float32Array(Math.max(floats, mark.data.length * 2));
            return mark.data;
        }

        function send(mark, count) {
            mark.count = count;
            if (!count) return;
            gl.bindBuffer(gl.ARRAY_BUFFER, mark.buffer);
            gl.bufferData(gl.ARRAY_BUFFER, mark.data.subarray(0, count * mark.stride), gl.DYNAMIC_DRAW); // a new store each time: the card may still read the old one
        }

        function writeNodes(mark, s, from, to) {
            const d = room(mark, to - from);
            for (let i = from, o = 0; i < to; i++) { d[o++] = s.x[i]; d[o++] = s.y[i]; d[o++] = s.r[i]; d[o++] = s.alpha[i]; d[o++] = ((s.style[i] * 5 + s.heat[i]) * 2 + s.isNew[i]) * 8 + s.sign[i]; d[o++] = s.level[i]; d[o++] = s.was[i]; }
            send(mark, to - from);
        }

        function writeRings(mark, s, firstStyle, widthOf) {
            const d = room(mark, s.count);
            for (let i = 0, o = 0; i < s.count; i++) { d[o++] = s.x[i]; d[o++] = s.y[i]; d[o++] = s.r[i]; d[o++] = s.alpha[i]; d[o++] = s.style[i] + firstStyle; d[o++] = widthOf(i); }
            send(mark, s.count);
        }

        function writeLines(mark, s) {
            const d = room(mark, s.count);
            for (let i = 0, o = 0; i < s.count; i++) {
                d[o++] = s.x1[i]; d[o++] = s.y1[i]; d[o++] = s.x2[i]; d[o++] = s.y2[i];
                d[o++] = s.cx ? s.cx[i] : (s.x1[i] + s.x2[i]) / 2; d[o++] = s.cy ? s.cy[i] : (s.y1[i] + s.y2[i]) / 2;
                d[o++] = s.style[i]; d[o++] = s.alpha[i]; d[o++] = s.level[i]; d[o++] = s.was[i];
            }
            send(mark, s.count);
        }

        function upload(list) {
            const m = parts.marks;
            writeNodes(m.under, list.nodes, 0, list.nodes.under);
            writeNodes(m.nodes, list.nodes, list.nodes.under, list.nodes.count);
            writeRings(m.rings, list.rings, 0, function (i) { return look.rings[list.rings.style[i]].width; });
            writeLines(m.edges, list.edges);
            writeLines(m.curves, list.curves);
        }

        /** False when some of the labels are not ready. They are left out. */
        function writeLabels(mark, labels, isNew) {
            const atlas = parts.atlas, texts = atlas.layoutAll(labels, isNew), solid = atlas.place({ x: 1, y: 1, width: 2, height: 2 }), plate = look.labels.length;
            let count = 0, o = 0;
            texts.forEach(function (t) { if (t) count += 1 + t.pieces.length; });
            const d = room(mark, count);
            function quad(i, left, top, width, height, uv, style) {
                d[o++] = labels.x[i]; d[o++] = labels.y[i]; d[o++] = left; d[o++] = top; d[o++] = width; d[o++] = height;
                d[o++] = uv[0]; d[o++] = uv[1]; d[o++] = uv[2]; d[o++] = uv[3]; d[o++] = style; d[o++] = labels.level[i]; d[o++] = labels.was[i];
            }
            const pad = Math.round(3 * dpr), beside = Math.round(activity.scene.BESIDE_PX * dpr);
            function leftOf(i, t) { return labels.align[i] === 0 ? -Math.round(t.width / 2) : labels.align[i] > 0 ? beside : -beside - t.width; }
            function topOf(i) { return Math.round(labels.offset[i] * dpr); }
            texts.forEach(function (t, i) { if (t) quad(i, leftOf(i, t) - pad, topOf(i) - dpr, t.width + 2 * pad, (look.labels[labels.style[i]].size + 4) * dpr, solid, labels.style[i] < 2 ? plate : plate + 1); });
            texts.forEach(function (t, i) {
                if (t) t.pieces.forEach(function (p, n) { quad(i, t.at[n] + leftOf(i, t), topOf(i) - 2, p.width, p.height, atlas.place(p), labels.style[i]); });
            });
            send(mark, count);
            atlas.flush();
            return !texts.includes(null);
        }

        return { init: init, place: place, resize: resize, setLook: setLook, draw: draw, dispose: dispose };
    }

    function build(gl, look) {
        const programs = {}, quad = [-1, -1, 1, -1, 1, 1, -1, -1, 1, 1, -1, 1], straight = [0, -1, 1, -1, 1, 1, 0, -1, 1, 1, 0, 1], bent = [], band = [];
        for (let s = 0; s < SEGMENTS; s++) { const a = s / SEGMENTS, b = (s + 1) / SEGMENTS; bent.push(a, -1, b, -1, b, 1, a, -1, b, 1, a, 1); }
        bent.push(3, 0, 2, 0.45, 2, -0.45); // the head is of the same shape as its line: a line that comes later in the list lies over both
        for (let s = 0; s < RING_SEGMENTS; s++) {
            const [a, b] = [s, (s + 1) % RING_SEGMENTS].map(function (n) { return [Math.cos(n / RING_SEGMENTS * 2 * Math.PI), Math.sin(n / RING_SEGMENTS * 2 * Math.PI)]; });
            band.push(a[0], a[1], b[0], b[1], 2 * b[0], 2 * b[1], a[0], a[1], 2 * b[0], 2 * b[1], 2 * a[0], 2 * a[1]);
        }
        Object.keys(SHADERS).forEach(function (name) { programs[name] = createProgram(gl, SHADERS[name][0], SHADERS[name][1]); });
        paint(gl, programs, look);
        writeLetters(gl, look);
        const circle = [3, 1, 1], node = circle.concat(2), line = [4, 2, 2, 2];
        return {
            programs: programs, stars: null, atlas: null, version: null, isReady: true,
            marks: {
                under: createMark(gl, quad, node), nodes: createMark(gl, quad, node), rings: createMark(gl, band, circle.concat(1)), pulses: createMark(gl, band, circle.concat(1)),
                edges: createMark(gl, straight, line), curves: createMark(gl, bent, line),
                text: createMark(gl, quad, [2, 4, 4, 1, 2])
            }
        };
    }

    /** Everything of a look that the shaders keep. */
    function paint(gl, programs, look) {
        function set(program, values) {
            gl.useProgram(program.program);
            Object.keys(values).forEach(function (name) { gl[values[name][0]](program.at(name), values[name][1]); });
        }
        function floats(list) { return ['uniform1fv', new Float32Array(list)]; }
        function colors(list) { return ['uniform4fv', premultiplied(list)]; }
        const none = [0, 0, 0, 0], rings = look.rings.slice();
        while (rings.length < FEW_STYLES) rings.push({ color: none, width: 0 });
        const circles = rings.concat(look.pulses), nodes = look.nodes.concat(look.renamed, look.conflict), letters = look.letters;
        set(programs.node, {
            uFill: colors(each(nodes, 'fill')), uStroke: colors(each(nodes, 'stroke')),
            uShape: ['uniform2fv', new Float32Array(nodes.flatMap(function (n) { return [n.width, n.letter]; }))],
            uLetterFill: colors(each(letters.looks, 'fill')), uLetterStroke: colors(each(letters.looks, 'stroke')), uLetterColor: colors(each(letters.looks, 'color')),
            uLetterWidth: floats(each(letters.looks, 'width')), uLetterFrom: ['uniform1f', letters.from], uDashes: ['uniform2fv', new Float32Array(letters.dashes)], uLetters: ['uniform1i', 1],
            uLetterField: ['uniform4fv', new Float32Array([LETTER_CELL, LETTER_CAPITAL, LETTER_REACH, letters.height])],
            uHeat: colors(look.heat.colors.concat([look.renamed.fill])), uHeatAlpha: floats(look.heat.alpha), uHeatRadius: ['uniform1f', look.heat.radius]
        });
        set(programs.line, { uColor: colors(each(look.edges, 'color')), uWidth: floats(each(look.edges, 'width')), uArrow: ['uniform2fv', new Float32Array(look.edges.flatMap(function (e) { return [e.arrow || 0, e.back || 0]; }))] });
        set(programs.ring, { uColor: colors(each(circles, 'color')) });
        set(programs.text, { uColor: colors(each(look.labels, 'color').concat([look.plate, look.firstPlate])) });

        [programs.node, programs.line, programs.text].forEach(function (p) {
            set(p, { uStrengths: ['uniform4fv', new Float32Array(p === programs.text ? look.strengths.names : look.strengths.marks)] });
        });
        Object.keys(programs).forEach(function (name) { set(programs[name], { uBack: ['uniform3fv', new Float32Array(look.background.slice(0, 3))] }); });
    }

    /** Four numbers for each star, evenly from 0 to 1: the same ones on every machine. */
    function createStars(gl) {
        const program = createProgram(gl, STAR[0], STAR[1]), array = gl.createVertexArray(), stars = new Float32Array(STARS * 4);
        let seed = STARS_SEED;
        for (let i = 0; i < stars.length; i++) {
            seed = (Math.imul(seed, 1664525) + 1013904223) >>> 0;
            let v = Math.imul(seed ^ (seed >>> 15), 2246822519);
            v = Math.imul(v ^ (v >>> 13), 3266489917);
            stars[i] = ((v ^ (v >>> 16)) >>> 0) / 4294967296;
        }
        gl.bindVertexArray(array);
        gl.bindBuffer(gl.ARRAY_BUFFER, gl.createBuffer());
        gl.bufferData(gl.ARRAY_BUFFER, stars, gl.STATIC_DRAW);
        gl.enableVertexAttribArray(0);
        gl.vertexAttribPointer(0, 4, gl.FLOAT, false, 0, 0);
        gl.bindVertexArray(null);
        return { program: program, array: array };
    }

    function createProgram(gl, vertex, fragment) {
        const program = gl.createProgram(), places = {};
        [[gl.VERTEX_SHADER, vertex], [gl.FRAGMENT_SHADER, fragment]].forEach(function (part) {
            const shader = gl.createShader(part[0]);
            gl.shaderSource(shader, part[1]);
            gl.compileShader(shader);
            if (!gl.getShaderParameter(shader, gl.COMPILE_STATUS)) throw new Error('A shader of the map cannot be used: ' + gl.getShaderInfoLog(shader));
            gl.attachShader(program, shader);
            gl.deleteShader(shader);
        });
        gl.linkProgram(program);
        if (!gl.getProgramParameter(program, gl.LINK_STATUS)) throw new Error('The shaders of the map do not fit together: ' + gl.getProgramInfoLog(program));
        return { program: program, at: function (name) { return name in places ? places[name] : (places[name] = gl.getUniformLocation(program, name)); } };
    }

    /** One shape, drawn once for each entry of the buffer. `sizes` are the numbers of each attribute of an entry. */
    function createMark(gl, corners, sizes) {
        const stride = sizes.reduce(function (a, b) { return a + b; }, 0);
        const mark = { array: gl.createVertexArray(), buffer: gl.createBuffer(), corners: corners.length / 2, stride: stride, count: 0, data: new Float32Array(1024) }, shape = gl.createBuffer();
        gl.bindVertexArray(mark.array);
        gl.bindBuffer(gl.ARRAY_BUFFER, shape);
        gl.bufferData(gl.ARRAY_BUFFER, new Float32Array(corners), gl.STATIC_DRAW);
        gl.enableVertexAttribArray(0);
        gl.vertexAttribPointer(0, 2, gl.FLOAT, false, 0, 0);
        gl.bindBuffer(gl.ARRAY_BUFFER, mark.buffer);
        let offset = 0;
        sizes.forEach(function (size, i) {
            gl.enableVertexAttribArray(i + 1);
            gl.vertexAttribPointer(i + 1, size, gl.FLOAT, false, stride * 4, offset * 4);
            gl.vertexAttribDivisor(i + 1, 1);
            offset += size;
        });
        gl.bindVertexArray(null);
        return mark;
    }

    let known = null; // { font, data }: what is in the texture of the letters. It is the same for every map of the page, and takes some milliseconds.

    /**
     * The letters of the dots side by side, each with its middle in the middle of its cell. It is not a picture of them: each pixel has the distance to
     * the nearest edge, one half on the edge and more inside. From that the shader draws a letter at any size and place, so it can go with its dot exactly.
     * Drawn once by the browser, in the font of the names, and then only read. It is not in the texture of the names, because that one is written again when it is full.
     */
    function fieldOf(look) {
        const letters = look.letters, count = LETTERS.length - 1, canvas = document.createElement('canvas'), context = canvas.getContext('2d', { willReadFrequently: true });
        function fontOf(size) { return letters.weight + ' ' + size + 'px ' + look.font; }
        context.font = fontOf(100);
        const height = context.measureText('H').actualBoundingBoxAscent / 100;
        if (!(height > 0)) throw new Error('The browser does not tell the height of a letter, which the map needs for its dots.');
        const capital = LETTER_CAPITAL * LETTER_FINE, size = Math.round(capital / height), wide = Math.round(size * 1.5), high = Math.round(size * 1.2), reach = LETTER_REACH * LETTER_FINE, data = new Uint8Array(count * LETTER_CELL * LETTER_CELL);
        canvas.width = wide;
        canvas.height = high;
        context.font = fontOf(size); // a canvas forgets it with its size
        context.fillStyle = '#fff';
        context.textBaseline = 'alphabetic';
        for (let n = 0; n < count; n++) {
            context.clearRect(0, 0, wide, high);
            context.fillText(LETTERS[n + 1], size >> 2, size);
            write(n, context.getImageData(0, 0, wide, high).data, letters.eye[LETTERS[n + 1]] || [0, 0]);
        }

        function write(n, ink, eye) {
            // For each point how far it is up or down to one without ink, and to one with ink.
            const away = [new Uint8Array(wide * high).fill(reach + 1), new Uint8Array(wide * high).fill(reach + 1)];
            let x0 = wide, x1 = 0, y0 = high, y1 = 0;
            for (let y = 0, p = 0; y < high; y++) for (let x = 0; x < wide; x++, p++) {
                const own = ink[p * 4 + 3] > 127 ? 1 : 0;
                if (own) { x0 = Math.min(x0, x); x1 = Math.max(x1, x + 1); y0 = Math.min(y0, y); y1 = y + 1; }
                away[own][p] = 0;
                if (y > 0) away[1 - own][p] = Math.min(reach + 1, away[1 - own][p - wide] + 1);
            }
            for (let k = 0; k < 2; k++) for (let p = wide * (high - 1) - 1; p >= 0; p--) away[k][p] = Math.min(away[k][p], away[k][p + wide] + 1);

            const left = (x0 + x1) / 2 - eye[0] * capital, top = (y0 + y1) / 2 - eye[1] * capital;
            for (let j = 0; j < LETTER_CELL; j++) for (let i = 0; i < LETTER_CELL; i++) {
                const x = Math.floor(left + (i + 0.5 - LETTER_CELL / 2) * LETTER_FINE), y = Math.floor(top + (j + 0.5 - LETTER_CELL / 2) * LETTER_FINE);
                if (x < 0 || y < 0 || x >= wide || y >= high) continue; // far away from all ink
                const row = y * wide, own = away[1][row + x] === 0, other = away[own ? 0 : 1];
                let nearest = (reach + 0.5) * (reach + 0.5);
                for (let k = Math.max(0, x - reach), last = Math.min(wide - 1, x + reach); k <= last; k++) nearest = Math.min(nearest, (k - x) * (k - x) + other[row + k] * other[row + k]);
                data[(j * count + n) * LETTER_CELL + i] = Math.round((0.5 + (own ? 0.5 : -0.5) * (Math.sqrt(nearest) - 0.5) / reach) * 255); // the edge is between two points
            }
        }

        return data;
    }

    function writeLetters(gl, look) {
        const font = look.letters.weight + ' ' + look.font;
        if (!known || known.font !== font) known = { font: font, data: fieldOf(look) };
        gl.activeTexture(gl.TEXTURE1);
        gl.bindTexture(gl.TEXTURE_2D, gl.createTexture());
        gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, gl.LINEAR);
        gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, gl.LINEAR);
        gl.pixelStorei(gl.UNPACK_ALIGNMENT, 1); // one byte for a pixel. The names have four, so they do not mind.
        gl.texImage2D(gl.TEXTURE_2D, 0, gl.R8, (LETTERS.length - 1) * LETTER_CELL, LETTER_CELL, 0, gl.RED, gl.UNSIGNED_BYTE, known.data);
        gl.activeTexture(gl.TEXTURE0); // the one of the names, which everything else is about
    }

    /**
     * One texture with the text used lately, in rows. A small canvas holds the row that is being filled: the browser draws the text there, at the size of the
     * device pixels. The texture gets higher until it is of a good size. Then old text makes room for new, unless the text of one list alone needs more. The
     * text of the list that is shown is taken along each time, so no name goes away for the time of writing it again.
     * What does not fit into the largest is a gap.
     */
    function createAtlas(gl, look, dpr) {
        const width = Math.min(LAST_ATLAS, gl.getParameter(gl.MAX_TEXTURE_SIZE)), pieces = new Map(), layouts = new Map(), pad = 2;
        const line = Math.ceil(Math.max.apply(null, each(look.labels, 'size')) * dpr * 1.4) + 2 * pad, canvas = document.createElement('canvas');
        let texture = null, height = 0, x = 0, y = 0, sent = 0; // sent: the part of the row that is in the texture
        let list = 0, end = 0, made = 0, hasGaps = false;
        canvas.width = width;
        canvas.height = line;
        const context = canvas.getContext('2d', { willReadFrequently: true });
        context.fillStyle = '#fff';
        context.textBaseline = 'top';

        /** Another texture. `copy` is called while the old one can be read. */
        function change(size, copy) {
            const old = texture;
            height = Math.min(size, width);
            texture = gl.createTexture();
            gl.bindTexture(gl.TEXTURE_2D, texture); // the only one, so it stays bound
            [[gl.TEXTURE_MIN_FILTER, gl.NEAREST], [gl.TEXTURE_MAG_FILTER, gl.NEAREST], [gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE], [gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE]].forEach(function (p) { gl.texParameteri(gl.TEXTURE_2D, p[0], p[1]); });
            gl.texImage2D(gl.TEXTURE_2D, 0, gl.RGBA, width, height, 0, gl.RGBA, gl.UNSIGNED_BYTE, null);
            if (!old) return;
            const frame = gl.createFramebuffer();
            gl.bindFramebuffer(gl.FRAMEBUFFER, frame);
            gl.framebufferTexture2D(gl.FRAMEBUFFER, gl.COLOR_ATTACHMENT0, gl.TEXTURE_2D, old, 0);
            copy();
            gl.bindFramebuffer(gl.FRAMEBUFFER, null);
            gl.deleteFramebuffer(frame);
            gl.deleteTexture(old);
        }

        function grow() {
            const had = height;
            change(height * 2, function () { gl.copyTexSubImage2D(gl.TEXTURE_2D, 0, 0, 0, 0, 0, width, had); });
        }

        /** The first thing in a texture: a white place for the plates. */
        function begin() {
            startRow(0);
            context.fillRect(0, 0, 4, 4);
            x = 4;
        }

        /** Only the text of this list stays, side by side in the first rows. */
        function tidy() {
            flush();
            change(height, function () {
                begin();
                flush();
                let run = null, toX = x, toY = 0; // run: neighbors that stay neighbors are one copy
                function send() { if (run) gl.copyTexSubImage2D(gl.TEXTURE_2D, 0, run.toX, run.toY, run.x, run.y, run.width, line); }
                pieces.forEach(function (p, key) {
                    if (p.list !== list) { pieces.delete(key); return; }
                    if (toX + p.width > width) { toX = 0; toY += line; }
                    if (run && run.y === p.y && run.x + run.width === p.x && run.toY === toY) run.width += p.width;
                    else { send(); run = { x: p.x, y: p.y, toX: toX, toY: toY, width: p.width }; }
                    p.x = toX;
                    p.y = toY;
                    toX += p.width;
                });
                send();
                startRow(toY + line);
            });
            layouts.forEach(function (all, key) { if (all.pieces.some(function (p) { return p.list !== list; })) layouts.delete(key); });
        }

        function startRow(top) {
            context.clearRect(0, 0, width, line);
            x = sent = 0;
            y = top;
        }

        /** Sends what is new in the row. */
        function flush() {
            if (x === sent) return;
            gl.pixelStorei(gl.UNPACK_PREMULTIPLY_ALPHA_WEBGL, true);
            gl.texSubImage2D(gl.TEXTURE_2D, 0, sent, y, x - sent, line, gl.RGBA, gl.UNSIGNED_BYTE, context.getImageData(sent, 0, x - sent, line));
            sent = x;
        }

        /** False when the largest texture is full with the text of this list alone. */
        function makeRoom() {
            let own = 0, others = 0;
            pieces.forEach(function (p) { if (p.list === list) own += p.width * line; else others++; });
            if (height < width && (height < GOOD_ATLAS || own * 2 > width * height || !others)) grow();
            else if (others) tidy();
            else return false;
            return true;
        }

        /** Null when the time is over. */
        function piece(text, style) {
            const key = style + text, label = look.labels[style], known = pieces.get(key);
            if (known) { known.list = list; return known; }
            if (made && window.performance.now() >= end) return null;
            made++;
            context.font = label.weight + ' ' + label.size * dpr + 'px ' + look.font;
            const advance = context.measureText(text).width, wide = Math.ceil(advance) + 2 * pad, fresh = { advance: advance, x: 0, y: 0, width: 0, height: 0, list: list };
            if (x + wide > width) { flush(); startRow(y + line); }
            while (wide > width || y + line > height) if (wide > width || !makeRoom()) { hasGaps = true; return fresh; }
            context.save();
            context.beginPath();
            context.rect(x, 0, wide, line);
            context.clip(); // marks can be higher than the line
            context.fillText(text, x + pad, pad);
            context.restore();
            Object.assign(fresh, { x: x, y: y, width: wide, height: line });
            x += wide;
            pieces.set(key, fresh);
            return fresh;
        }

        /** The pieces of a text and where each begins. Null when the time is over. */
        function layout(text, style) {
            const key = style + text, known = layouts.get(key);
            if (known) return known;
            const all = { pieces: [], at: [], width: 0, list: list };
            for (const part of SIMPLE.test(text) ? Array.from(text) : [text]) {
                const p = piece(part, style);
                if (!p) return null;
                if (part !== ' ') { all.pieces.push(p); all.at.push(Math.round(all.width) - pad); }
                all.width += p.advance;
            }
            all.width = Math.ceil(all.width);
            // Those of this list stay: they say which text is shown when the texture needs room.
            if (layouts.size >= MOST_LAYOUTS) layouts.forEach(function (old, name) { if (old.list !== list) layouts.delete(name); });
            layouts.set(key, all);
            return all;
        }

        /** One for each label; null for those there was no time for. The next call goes on where this one stopped. */
        function layoutAll(labels, isNew) {
            if (isNew) list++;
            end = window.performance.now() + SLICE_MS;
            made = 0;
            for (let i = 0; i < labels.count; i++) {
                const known = layouts.get(labels.style[i] + labels.text[i]);
                if (known) { known.list = list; known.pieces.forEach(function (p) { p.list = list; }); }
            }
            if (isNew && hasGaps) {
                // There is room again without the text of the list before. A gap has no width.
                hasGaps = false;
                layouts.forEach(function (all, key) { if (all.pieces.some(function (p) { return p.width === 0; })) layouts.delete(key); });
                tidy();
            }
            const all = [];
            for (let i = 0; i < labels.count; i++) all.push(layout(labels.text[i], labels.style[i]));
            return all;
        }

        function place(p) { return [p.x / width, p.y / height, p.width / width, p.height / height]; }

        change(FIRST_ATLAS);
        begin();
        return { layoutAll: layoutAll, flush: flush, place: place, dispose: function () { gl.deleteTexture(texture); } };
    }

    activity.renderer = { create: create, theme: theme, LETTERS: LETTERS, FIRST_SIGN: FIRST_SIGN };
})();
