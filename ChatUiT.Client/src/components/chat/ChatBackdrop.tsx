import React, { useEffect, useRef, useState } from 'react'
import './ChatBackdrop.css'

/** Most canvas pixels drawn; larger columns render at a lower resolution and are scaled up */
const MAX_RENDER_PIXELS = 1920 * 1080
/** Milliseconds between drawn frames */
const FRAME_INTERVAL = 1000 / 30
/** Animation seconds per real second */
const SPEED = 0.01
/** Number of ribbons */
const RIBBONS = 5

const VERTEX_SHADER = `
attribute vec2 aPos;
void main() { gl_Position = vec4(aPos, 0.0, 1.0); }
`

const FRAGMENT_SHADER = `
precision highp float;
uniform vec2 uSize;
uniform float uTime;
uniform vec3 uBg;
uniform vec3 uRibbon;
uniform float uLight;
// Per ribbon: travel speed (signed), phase, wave frequency, wave amplitude
uniform vec4 uWave[${RIBBONS}];
// Per ribbon: base height, half-width, strength, twist speed (signed)
uniform vec4 uShape[${RIBBONS}];

// Centre line of a ribbon: a wave travelling sideways around a slowly drifting base height
float centre(float x, vec4 wave, vec4 shape, float t) {
  float base = shape.x + 0.12 * sin(t * 0.15 * abs(wave.x) + wave.y * 1.7);
  return base + wave.w * sin(x * wave.z + t * wave.x + wave.y) + 0.35 * wave.w * sin(x * wave.z * 1.9 - t * wave.x * 0.6 + wave.y * 2.3);
}

// Signed half-width of a ribbon; a sign change is a twist
float halfWidth(float x, vec4 wave, vec4 shape, float t) {
  return shape.y * sin(x * wave.z * 0.8 + t * shape.w + wave.y * 3.1);
}

float hash(vec2 p) {
  return fract(sin(dot(p, vec2(12.9898, 78.233))) * 43758.5453);
}

float noise(vec2 p) {
  vec2 i = floor(p);
  vec2 f = fract(p);
  vec2 u = f * f * (3.0 - 2.0 * f);
  return mix(mix(hash(i), hash(i + vec2(1.0, 0.0)), u.x), mix(hash(i + vec2(0.0, 1.0)), hash(i + vec2(1.0, 1.0)), u.x), u.y);
}

float fbm(vec2 p) {
  float v = 0.0;
  float a = 0.5;
  for (int k = 0; k < 4; k++) {
    v += a * noise(p);
    p *= 2.03;
    a *= 0.5;
  }
  return v;
}

// Glow of an edge at perpendicular distance d (in heights): thin core, inner glow, wide halo
float edge(float d, float px) {
  return exp(-pow(d / (1.3 * px), 2.0)) + 0.25 * exp(-d / (6.0 * px)) + 0.06 * exp(-d / 0.06);
}

void main() {
  vec2 uv = gl_FragCoord.xy / uSize;
  float aspect = uSize.x / uSize.y;
  float px = 1.0 / uSize.y;
  float x = uv.x;
  float y = uv.y;
  float t = uTime;
  float e = 0.001;

  float light = 0.0;
  float nearSum = 0.0;
  float nearSq = 0.0;
  float coreSum = 0.0;
  float coreSq = 0.0;
  for (int k = 0; k < ${RIBBONS}; k++) {
    vec4 wave = uWave[k];
    vec4 shape = uShape[k];
    float c = centre(x, wave, shape, t);
    float h = halfWidth(x, wave, shape, t);
    float c2 = centre(x + e, wave, shape, t);
    float h2 = halfWidth(x + e, wave, shape, t);
    float a = c + h;
    float b = c - h;
    float slopeA = (c2 + h2 - a) / e / aspect;
    float slopeB = (c2 - h2 - b) / e / aspect;
    float slopeC = (c2 - c) / e / aspect;
    float dA = abs(y - a) / sqrt(1.0 + slopeA * slopeA);
    float dB = abs(y - b) / sqrt(1.0 + slopeB * slopeB);
    float dC = abs(y - c) / sqrt(1.0 + slopeC * slopeC);

    float span = max(abs(h), 0.0001);
    float inside = smoothstep(-1.5 * px, 1.5 * px, span - abs(y - c));
    float across = clamp((y - c) / (h + sign(h) * 0.0001), -1.0, 1.0) * 0.5 + 0.5;
    float sheet = inside * mix(0.15, 1.0, across * across) * (0.22 + 0.005 / (span + 0.01));

    float envelope = 0.3 + 0.7 * pow(0.5 + 0.5 * sin(x * 2.2 + t * wave.x * 0.7 + wave.y * 5.0), 2.0);
    float weight = shape.z * envelope;
    light += weight * (edge(dA, px) * 0.85 + edge(dB, px) * 0.3 + sheet);

    float near = weight * exp(-dC / 0.06);
    float core = weight * exp(-pow(dC / 0.015, 2.0));
    nearSum += near;
    nearSq += near * near;
    coreSum += core;
    coreSq += core * core;
  }

  light += 0.45 * 0.5 * (nearSum * nearSum - nearSq) + 0.5 * 0.5 * (coreSum * coreSum - coreSq);

  float fog = fbm(vec2(x * aspect, y) * 1.6 + vec2(t * 0.05, -t * 0.02));
  light += 0.04 * fog;

  float vignette = 1.0 - 0.3 * smoothstep(0.35, 0.85, length((uv - 0.5) * vec2(1.0, 1.2)));
  float dither = (hash(gl_FragCoord.xy + fract(t)) - 0.5) / 255.0;

  float lum = dot(uRibbon, vec3(0.2126, 0.7152, 0.0722));
  vec3 tint = clamp(mix(vec3(lum), uRibbon, 1.6), 0.0, 1.0);

  vec3 glow = tint * (light * 0.6 + 0.15 * pow(max(light - 1.2, 0.0), 1.6));
  vec3 dark = uBg * vignette * 0.7 + (1.0 - exp(-glow));
  vec3 bright = mix(uBg, tint * 0.85, 1.0 - exp(-light * 0.4));
  gl_FragColor = vec4(mix(dark, bright, uLight) + dither, 1.0);
}
`

/** Reads a computed colour as 0-1 RGB by painting it on a 1x1 canvas */
const toRgb = (ctx: CanvasRenderingContext2D, colour: string): [number, number, number] => {
  ctx.clearRect(0, 0, 1, 1)
  ctx.fillStyle = colour
  ctx.fillRect(0, 0, 1, 1)
  const [r, g, b] = ctx.getImageData(0, 0, 1, 1).data
  return [r / 255, g / 255, b / 255]
}

const random = (min: number, max: number) => min + Math.random() * (max - min)
const randomSign = () => (Math.random() < 0.5 ? -1 : 1)

/** Random per-ribbon values: spread base heights, slow speeds in random directions, varied shapes */
const randomRibbons = () => {
  const wave = new Float32Array(RIBBONS * 4)
  const shape = new Float32Array(RIBBONS * 4)
  const bases = Array.from({ length: RIBBONS }, (_, i) => 0.12 + (0.76 * i) / (RIBBONS - 1) + random(-0.05, 0.05))
  bases.sort(() => Math.random() - 0.5)
  for (let i = 0; i < RIBBONS; i++) {
    wave.set([randomSign() * random(0.6, 1.4), random(0, 2 * Math.PI), random(2.5, 5), random(0.1, 0.2)], i * 4)
    shape.set([bases[i], random(0.05, 0.12), random(0.55, 1), randomSign() * random(0.3, 0.8)], i * 4)
  }
  return { wave, shape }
}

const compile = (gl: WebGLRenderingContext, type: number, source: string) => {
  const shader = gl.createShader(type)!
  gl.shaderSource(shader, source)
  gl.compileShader(shader)
  return shader
}

/** Links the ribbon program, or returns null when the shaders do not compile or link */
const createProgram = (gl: WebGLRenderingContext) => {
  const program = gl.createProgram()!
  const vertex = compile(gl, gl.VERTEX_SHADER, VERTEX_SHADER)
  const fragment = compile(gl, gl.FRAGMENT_SHADER, FRAGMENT_SHADER)
  gl.attachShader(program, vertex)
  gl.attachShader(program, fragment)
  gl.linkProgram(program)
  gl.deleteShader(vertex)
  gl.deleteShader(fragment)
  if (gl.getProgramParameter(program, gl.LINK_STATUS)) return program
  gl.deleteProgram(program)
  return null
}

/**
 * Glowing ribbons drawn with WebGL behind the chat column, each a wave with its own random slow sideways speed and direction.
 * Colours come from the --bg and --accent-2 tokens and follow theme and colour scheme changes.
 * Draws one still frame when the user prefers reduced motion, and stops drawing while paused.
 * Without WebGL, or when the shaders fail, the canvas stays empty and the page colour shows.
 * A lost WebGL context starts the drawing again once the browser restores it.
 */
const ChatBackdrop: React.FC<{ paused?: boolean }> = ({ paused = false }) => {
  const canvasRef = useRef<HTMLCanvasElement>(null)
  const bgProbeRef = useRef<HTMLSpanElement>(null)
  const ribbonProbeRef = useRef<HTMLSpanElement>(null)
  const [contextRestores, setContextRestores] = useState(0)

  useEffect(() => {
    const canvas = canvasRef.current
    const bgProbe = bgProbeRef.current
    const ribbonProbe = ribbonProbeRef.current
    if (!canvas || !bgProbe || !ribbonProbe || paused) return

    const gl = canvas.getContext('webgl', { antialias: false, alpha: false, preserveDrawingBuffer: false })
    if (!gl || gl.isContextLost()) return

    const program = createProgram(gl)
    if (!program) {
      canvas.width = 0
      canvas.height = 0
      return
    }
    gl.useProgram(program)

    const buffer = gl.createBuffer()
    gl.bindBuffer(gl.ARRAY_BUFFER, buffer)
    gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([-1, -1, 1, -1, -1, 1, 1, 1]), gl.STATIC_DRAW)
    const aPos = gl.getAttribLocation(program, 'aPos')
    gl.enableVertexAttribArray(aPos)
    gl.vertexAttribPointer(aPos, 2, gl.FLOAT, false, 0, 0)

    const uSize = gl.getUniformLocation(program, 'uSize')
    const uTime = gl.getUniformLocation(program, 'uTime')
    const uBg = gl.getUniformLocation(program, 'uBg')
    const uRibbon = gl.getUniformLocation(program, 'uRibbon')
    const uLight = gl.getUniformLocation(program, 'uLight')
    const ribbons = randomRibbons()
    gl.uniform4fv(gl.getUniformLocation(program, 'uWave'), ribbons.wave)
    gl.uniform4fv(gl.getUniformLocation(program, 'uShape'), ribbons.shape)

    const probeCtx = document.createElement('canvas').getContext('2d', { willReadFrequently: true })!
    const reducedMotion = window.matchMedia('(prefers-reduced-motion: reduce)')
    const darkScheme = window.matchMedia('(prefers-color-scheme: dark)')

    let frame = 0
    let last = 0
    const start = performance.now()

    const draw = (now: number) => {
      const time = reducedMotion.matches ? 8 : 8 + ((now - start) / 1000) * SPEED
      gl.uniform1f(uTime, time)
      gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4)
    }

    const loop = (now: number) => {
      frame = requestAnimationFrame(loop)
      if (now - last < FRAME_INTERVAL) return
      last = now
      draw(now)
    }

    const restart = () => {
      cancelAnimationFrame(frame)
      if (reducedMotion.matches) draw(performance.now())
      else frame = requestAnimationFrame(loop)
    }

    const readColours = () => {
      const bg = toRgb(probeCtx, getComputedStyle(bgProbe).color)
      const ribbon = toRgb(probeCtx, getComputedStyle(ribbonProbe).color)
      const luminance = 0.2126 * bg[0] + 0.7152 * bg[1] + 0.0722 * bg[2]
      gl.uniform3fv(uBg, bg)
      gl.uniform3fv(uRibbon, ribbon)
      gl.uniform1f(uLight, luminance > 0.5 ? 1 : 0)
      draw(performance.now())
    }

    const resize = () => {
      const scale = Math.min(1, Math.sqrt(MAX_RENDER_PIXELS / Math.max(1, canvas.clientWidth * canvas.clientHeight)))
      canvas.width = Math.max(1, Math.round(canvas.clientWidth * scale))
      canvas.height = Math.max(1, Math.round(canvas.clientHeight * scale))
      gl.viewport(0, 0, canvas.width, canvas.height)
      gl.uniform2f(uSize, canvas.width, canvas.height)
      draw(performance.now())
    }

    const resizeObserver = new ResizeObserver(resize)
    resizeObserver.observe(canvas)
    const themeObserver = new MutationObserver(readColours)
    themeObserver.observe(document.documentElement, { attributes: true, attributeFilter: ['data-theme', 'data-color-scheme'] })
    darkScheme.addEventListener('change', readColours)
    reducedMotion.addEventListener('change', restart)

    const contextLost = (event: Event) => {
      event.preventDefault()
      cancelAnimationFrame(frame)
    }
    const contextRestored = () => setContextRestores((count) => count + 1)
    canvas.addEventListener('webglcontextlost', contextLost)
    canvas.addEventListener('webglcontextrestored', contextRestored)

    resize()
    readColours()
    restart()

    return () => {
      cancelAnimationFrame(frame)
      resizeObserver.disconnect()
      themeObserver.disconnect()
      darkScheme.removeEventListener('change', readColours)
      reducedMotion.removeEventListener('change', restart)
      canvas.removeEventListener('webglcontextlost', contextLost)
      canvas.removeEventListener('webglcontextrestored', contextRestored)
      gl.deleteBuffer(buffer)
      gl.deleteProgram(program)
    }
  }, [paused, contextRestores])

  return (
    <div className="chat-backdrop" aria-hidden="true">
      <canvas ref={canvasRef} className="chat-backdrop__canvas" />
      <span ref={bgProbeRef} className="chat-backdrop__probe chat-backdrop__probe--bg" />
      <span ref={ribbonProbeRef} className="chat-backdrop__probe chat-backdrop__probe--ribbon" />
    </div>
  )
}

export default ChatBackdrop
