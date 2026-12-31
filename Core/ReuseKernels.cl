// RE-USE's causal convolution and Mamba recurrence. Keep the 16 states
// private to one work item and emit only the projected sequence. The
// two directions share the same memory layout as the OpenVINO graphs.
float silu(float v) { return v / (1.f + native_exp(-v)); }

kernel void causal(global const float* xz, global const float* w,
                   global float* u, int length) {
    int idx = get_global_id(0);
    int channel = idx % 256, row = idx / 256, dir = row / POINTS;
    int t = row % length;
    global const float* tap = w + dir * WEIGHTS + channel * 4;
    float v = w[dir * WEIGHTS + 1024 + channel];
    for (int k = 0; k <= min(t, 3); k++)
        v = fma(tap[3-k], xz[(row-k)*512+channel], v);
    u[idx] = silu(v);
}

kernel void coefficients(global const float* u, global const float* w, global float* bc) {
    int idx = get_global_id(0), row = idx / 36, feature = idx % 36;
    global const float* weights = w + (row/POINTS) * WEIGHTS + 1280 + feature * 256;
    float8 acc = 0.f;
    for (int i = 0; i < 32; i++)
        acc = fma(vload8(i, weights), vload8(i, u + row*256), acc);
    bc[idx] = dot(acc.lo + acc.hi, (float4)(1.f));
}

kernel void scan(global const float* u, global const float* bc, global const float* xz,
                 global const float* w, global float* result, int length) {
    int idx = get_global_id(0);
    int ch = idx % 256, first = (idx/256) * length, dir = first/POINTS;
    w += dir * WEIGHTS + 1280 + 36*256;
    float4 dt_weight = vload4(ch, w);
    float bias = w[1024 + ch];
    float16 a = vload16(ch, w + 1280);
    float d = w[1280 + 4096 + ch];
    float16 state = 0.f;
    for (int t = 0; t < length; t++) {
        int row = first + t;
        global const float* params = bc + row*36;
        float raw = dot(dt_weight, vload4(0, params)) + bias;
        float dt = fmax(raw, 0.f) + log1p(native_exp(-fabs(raw)));
        float x = u[row*256+ch];
        float16 b = vload16(0, params+4);
        float16 c = vload16(0, params+20);
        state = fma(native_exp(dt * a), state, (dt*x)*b);
        float16 y = state*c;
        float8 pair = y.lo+y.hi;
        float gate = silu(xz[row*512 + 256 + ch]);
        int dest = dir ? first+length-1-t : row;
        result[dest*256+ch] = (dot(pair.lo+pair.hi,(float4)(1.f)) + d*x)*gate / 64.f;
    }
}
