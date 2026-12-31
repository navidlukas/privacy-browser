namespace PrivacyBrowser
{
    // Fingerprinting protection: a small script that runs first in every page and frame.
    // It adds tiny invisible noise to canvas, WebGL and audio read-outs (different per site and per
    // browser session), shows a common graphics card name (also per site and session) and common CPU / memory values.
    // Replaced functions still look like the browser's own functions.
    static class Fingerprint
    {
        public static string Script(string config)
        {
            return Body.Replace("%CONFIG%", config);
        }

        const string Body = @"(function () {
'use strict';
var C = %CONFIG%;
var top = location.hostname;
try { var a = location.ancestorOrigins; if (a && a.length) top = new URL(a[a.length - 1]).hostname; } catch (e) {}
var on = C.def;
for (var hn = top; hn; hn = hn.indexOf('.') < 0 ? '' : hn.slice(hn.indexOf('.') + 1))
  if (Object.prototype.hasOwnProperty.call(C.sites, hn)) { on = C.sites[hn]; break; }
if (!on) return;

var seed = 2166136261, s = C.secret + '|' + top;
for (var i = 0; i < s.length; i++) { seed ^= s.charCodeAt(i); seed = Math.imul(seed, 16777619); }
function h(n) { var x = Math.imul(n ^ seed, 2654435761); x ^= x >>> 15; x = Math.imul(x, 2246822519); x ^= x >>> 13; return x >>> 0; }

// Replaced functions report the original's source text, so they look untouched.
var real = new WeakMap();
function disguise(orig, apply) { var p = new Proxy(orig, { apply: apply }); real.set(p, orig); return p; }
Function.prototype.toString = disguise(Function.prototype.toString, function (t, self, args) { return Reflect.apply(t, real.get(self) || self, args); });
function wrap(obj, name, fn) {
  if (obj && typeof obj[name] === 'function') obj[name] = disguise(obj[name], fn);
}
function fixed(obj, name, value) {
  var d = obj && Object.getOwnPropertyDescriptor(obj, name);
  if (!d || !d.get) return;
  Object.defineProperty(obj, name, { get: disguise(d.get, function () { return value; }), configurable: true, enumerable: d.enumerable });
}
// About 1 pixel in 13 changes; only those are worked out (fast even for large canvases).
function noise(data) { var n = data.length >> 2; for (var p = h(1) % 13; p < n; p += 1 + h(p) % 25) data[p << 2] ^= 1; return data; }

// Canvas
var getImageData = CanvasRenderingContext2D.prototype.getImageData;
wrap(CanvasRenderingContext2D.prototype, 'getImageData', function (t, self, args) {
  var img = Reflect.apply(t, self, args); noise(img.data); return img;
});
function noisyCopy(canvas) {
  if (!canvas.width || !canvas.height) return canvas;
  var c = document.createElement('canvas'); c.width = canvas.width; c.height = canvas.height;
  var ctx = c.getContext('2d'); ctx.drawImage(canvas, 0, 0);
  var img = Reflect.apply(getImageData, ctx, [0, 0, c.width, c.height]);
  noise(img.data); ctx.putImageData(img, 0, 0); return c;
}
wrap(HTMLCanvasElement.prototype, 'toDataURL', function (t, self, args) { return Reflect.apply(t, noisyCopy(self), args); });
wrap(HTMLCanvasElement.prototype, 'toBlob', function (t, self, args) { return Reflect.apply(t, noisyCopy(self), args); });

// WebGL: a common real graphics card, picked per site and per session
var gpus = [
  ['Intel', 'Intel(R) UHD Graphics 620'], ['Intel', 'Intel(R) UHD Graphics 630'], ['Intel', 'Intel(R) Iris(R) Xe Graphics'],
  ['Intel', 'Intel(R) HD Graphics 620'], ['NVIDIA', 'NVIDIA GeForce GTX 1650'], ['NVIDIA', 'NVIDIA GeForce GTX 1060 6GB'],
  ['NVIDIA', 'NVIDIA GeForce RTX 3060'], ['NVIDIA', 'NVIDIA GeForce RTX 2060'], ['AMD', 'AMD Radeon(TM) Graphics'],
  ['AMD', 'AMD Radeon RX 580 Series']
];
var gpu = gpus[h(7919) % gpus.length];
[window.WebGLRenderingContext, window.WebGL2RenderingContext].forEach(function (G) {
  if (!G) return;
  wrap(G.prototype, 'getParameter', function (t, self, args) {
    if (args[0] === 0x9245) return 'Google Inc. (' + gpu[0] + ')';
    if (args[0] === 0x9246) return 'ANGLE (' + gpu[0] + ', ' + gpu[1] + ' Direct3D11 vs_5_0 ps_5_0, D3D11)';
    return Reflect.apply(t, self, args);
  });
  wrap(G.prototype, 'readPixels', function (t, self, args) {
    var r = Reflect.apply(t, self, args);
    if (args[6] instanceof Uint8Array) noise(args[6]);
    return r;
  });
});

// Audio
var done = new WeakSet();
if (window.AudioBuffer) wrap(AudioBuffer.prototype, 'getChannelData', function (t, self, args) {
  var d = Reflect.apply(t, self, args);
  if (!done.has(d)) { done.add(d); for (var i = 0; i < d.length; i += 97) d[i] += ((h(i) % 1000) - 500) * 1e-10; }
  return d;
});
if (window.AnalyserNode) wrap(AnalyserNode.prototype, 'getFloatFrequencyData', function (t, self, args) {
  var r = Reflect.apply(t, self, args), a = args[0];
  if (a) for (var i = 0; i < a.length; i++) a[i] += ((h(i) % 100) - 50) * 1e-4;
  return r;
});

// Hardware
fixed(Navigator.prototype, 'hardwareConcurrency', 8);
fixed(Navigator.prototype, 'deviceMemory', 8);
})();";
    }
}
