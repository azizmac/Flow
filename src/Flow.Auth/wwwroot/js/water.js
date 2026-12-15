// Вода на экранах входа. Прозрачный холст находится за формой, при недоступном WebGL остаётся SVG.
(() => {
    'use strict';
    const canvas = document.querySelector('.auth-waves canvas');
    const forced = matchMedia('(forced-colors: active)');
    if (!canvas || forced.matches) return;
    const gl = canvas.getContext('webgl2', { powerPreference: 'low-power', depth: false, antialias: true });
    if (!gl) return;

    // Несколько волн разного направления и периода складываются в одной сетке.
    // Вместе с высотой считаем наклон, чтобы отражение следовало за поверхностью.
    const vertex = `#version 300 es
        uniform float time;
        uniform ivec2 grid;
        out vec3 surface;
        out vec2 position;

        void swell(vec2 k, float amplitude, float speed, float phase) {
            float angle = dot(k, position) - speed*time + phase;
            surface += amplitude * vec3(sin(angle), k*cos(angle));
        }

        void main() {
            int strip = (grid.x + 1) * 2;
            int row = gl_VertexID / strip;
            int column = (gl_VertexID % strip) / 2;
            if (row % 2 == 1) column = grid.x - column;
            position = vec2(column, row + gl_VertexID % 2) / vec2(grid);
            surface = vec3(0.);
            swell(vec2(7.7, -4.3), .080, .46, .5);
            swell(vec2(10.6, 10.3), .036, .68, -.3);
            swell(vec2(-13.1, 26.2), .016, .84, 2.2);
            swell(vec2(16.2, 43.4), .008, 1.15, -.4);
            swell(vec2(-28.8, 77.5), .0038, 1.37, 1.0);
            swell(vec2(36.7, -121.1), .0023, 1.71, .2);
            swell(vec2(56.1, 155.3), .0012, 2.12, .3);
            swell(vec2(-93.7, 223.5), .0007, 2.6, -1.5);
            float y = .38 + .82*position.y - surface.x;
            gl_Position = vec4(position.x*2.-1., 1.-y*2., 0., 1.);
        }`;

    const fragment = `#version 300 es
        precision highp float;
        uniform float time;
        in vec3 surface;
        in vec2 position;
        out vec4 color;

        void main() {
            vec2 p = position;
            float depth = smoothstep(.16,.88,p.y);
            // Короткая рябь меняет только отражение, не силуэт волны.
            vec2 ripples = sin(vec2(98., -142.)*p.x + vec2(369.,582.)*p.y + vec2(-3.2,2.4)*time
                                + surface.x*18. + sin(p.yx*vec2(51.,29.)+time));
            ripples += .45*sin(p.x*vec2(225., -313.) + p.y*vec2(-751., 962.) - time*4. + ripples.yx);
            vec2 slope = surface.yz*vec2(.53,.32) + ripples*vec2(.057,.085);
            vec3 normal = normalize(vec3(-slope.x, 1., -slope.y));
            vec3 eye = normalize(vec3((.5-p.x)*.5, .38+p.y*.20, 1.));
            vec3 ray = reflect(-eye, normal);
            float fresnel = pow(1.-clamp(dot(normal,eye),0.,1.), 3.);
            float height = smoothstep(-.1, .16, surface.x);
            vec3 deep = vec3(.014,.063,.17);
            vec3 blue = vec3(.127,.302,.84);
            vec3 water = mix(deep, blue, height*.9);
            water += vec3(.0,.22,.33)*height*height;
            float strip = ray.y + .1*ray.x - .14;
            float light = .12+.88*pow(max(0.,1.-abs(ray.x-.06)),2.5);
            // Узкий блик растягивается до размера пикселя на дальних склонах.
            float blur = min(.38, fwidth(strip)*.42);
            float specular = .062/(.062+blur)*exp(-abs(strip)/(.062+blur));
            vec3 sky = vec3(.023,.096,.27) + vec3(.095,.29,.62)*exp(-abs(strip)*2.8);
            sky *= .24+.76*smoothstep(-.18,.19,strip);
            sky += vec3(.54,.78,1.)*light*exp(-abs(strip)*6.);
            water = mix(water, sky, .43+.33*fresnel);
            water += vec3(.78,.89,1.) * light*specular;
            water += vec3(.022, .094, .145) * height;
            water = mix(vec3(.067,.18,.4)+water*.57, water, smoothstep(.0,.17,p.y));
            water += vec3(.12,.37,.52)*height*height*exp(-p.y*64.);
            water = mix(water, deep, .85*depth);
            color = vec4(water, 1.);
        }`;

    const program = gl.createProgram();
    if (!program) return;
    for (const [type, source] of [[gl.VERTEX_SHADER, vertex], [gl.FRAGMENT_SHADER, fragment]]) {
        const shader = gl.createShader(type);
        if (!shader) {
            gl.deleteProgram(program);
            return;
        }
        gl.shaderSource(shader, source);
        gl.compileShader(shader);
        gl.attachShader(program, shader);
        gl.deleteShader(shader);
    }
    gl.linkProgram(program);
    if (!gl.getProgramParameter(program, gl.LINK_STATUS)) {
        gl.deleteProgram(program);
        return;
    }

    gl.useProgram(program);
    const timeUniform = gl.getUniformLocation(program, 'time');
    const gridUniform = gl.getUniformLocation(program, 'grid');
    const reduced = matchMedia('(prefers-reduced-motion: reduce)');
    let frame, previous = 0, time = 0, vertices;

    function draw(now) {
        if (!previous || now - previous >= 32) {
            if (previous) time += Math.min(now - previous, 80) / 1000;
            previous = now;
            gl.clear(gl.COLOR_BUFFER_BIT);
            gl.uniform1f(timeUniform, time);
            gl.drawArrays(gl.TRIANGLE_STRIP, 0, vertices);
            if (!gl.isContextLost() && !canvas.parentElement.classList.contains('ready'))
                canvas.parentElement.classList.add('ready');
        }
        if (!reduced.matches) frame = requestAnimationFrame(draw);
    }

    function refresh() {
        cancelAnimationFrame(frame);
        if (document.hidden || forced.matches || gl.isContextLost()) return;
        frame = requestAnimationFrame(resize);
    }

    function resize(now) {
        const { clientWidth: width, clientHeight: height } = canvas;
        if (!width || !height) return;
        // Ограничиваем число пикселей и частоту кадров, в том числе на Retina.
        const scale = Math.min(devicePixelRatio, 2, Math.sqrt(1400000 / (width * height)));
        const w = Math.round(width * scale), h = Math.round(height * scale);
        if (canvas.width !== w) canvas.width = w;
        if (canvas.height !== h) canvas.height = h;
        gl.viewport(0, 0, canvas.width, canvas.height);
        const cols = Math.min(420, Math.ceil(canvas.width / 3));
        const rows = Math.max(128, Math.min(196, Math.ceil(canvas.height / 3)));
        gl.uniform2i(gridUniform, cols, rows);
        vertices = (cols + 1) * 2 * rows;
        previous = 0;
        draw(now);
    }

    canvas.addEventListener('webglcontextlost', () => {
        cancelAnimationFrame(frame);
        canvas.parentElement.classList.remove('ready');
    });
    new ResizeObserver(refresh).observe(canvas);
    document.addEventListener('visibilitychange', refresh);
    reduced.addEventListener('change', refresh);
    forced.addEventListener('change', refresh);
})();
