(() => {
  // Compact ISO/IEC 18004 Byte-mode QR encoder (Versions 1-20, ECC Level L, up to 858 bytes).
  const TOTAL_CW = [0,26,44,70,100,134,172,196,242,292,346,404,466,532,581,655,733,815,901,991,1085];
  const EC_PER_BLK = [0,7,10,15,20,26,18,20,24,30,18,20,24,26,30,22,24,28,30,28,28];
  const NUM_BLKS = [0,1,1,1,1,1,2,2,2,2,4,4,4,4,4,6,6,6,6,7,8];
  const ALIGN = [
    [],[],[6,18],[6,22],[6,26],[6,30],[6,34],[6,22,38],[6,24,42],[6,26,46],[6,28,50],
    [6,30,54],[6,32,58],[6,34,62],[6,26,46,66],[6,26,48,70],[6,26,50,74],[6,30,54,78],
    [6,30,56,82],[6,30,58,86],[6,34,62,90]
  ];

  const GF_EXP = new Uint8Array(512);
  const GF_LOG = new Uint8Array(256);
  for (let i = 0, x = 1; i < 255; i++) {
    GF_EXP[i] = x;
    GF_LOG[x] = i;
    x <<= 1;
    if (x & 0x100) x ^= 0x11D;
  }
  for (let i = 255; i < 512; i++) GF_EXP[i] = GF_EXP[i - 255];

  function gfMul(a, b) {
    return a === 0 || b === 0 ? 0 : GF_EXP[GF_LOG[a] + GF_LOG[b]];
  }

  function rsGenerator(degree) {
    let poly = [1];
    for (let i = 0; i < degree; i++) {
      const next = new Array(poly.length + 1).fill(0);
      const factor = GF_EXP[i];
      for (let j = 0; j < poly.length; j++) {
        next[j] ^= poly[j];
        next[j + 1] ^= gfMul(poly[j], factor);
      }
      poly = next;
    }
    return poly;
  }

  function rsCompute(data, ecLen) {
    const gen = rsGenerator(ecLen);
    const rem = new Uint8Array(ecLen);
    for (let i = 0; i < data.length; i++) {
      const factor = data[i] ^ rem[0];
      for (let j = 0; j < ecLen - 1; j++) rem[j] = rem[j + 1] ^ gfMul(gen[j + 1], factor);
      rem[ecLen - 1] = gfMul(gen[ecLen], factor);
    }
    return rem;
  }

  function encodeData(bytes) {
    let version = 0;
    for (let v = 1; v <= 20; v++) {
      const dataCw = TOTAL_CW[v] - EC_PER_BLK[v] * NUM_BLKS[v];
      const countBits = v <= 9 ? 8 : 16;
      const cap = Math.floor((dataCw * 8 - 4 - countBits) / 8);
      if (bytes.length <= cap) { version = v; break; }
    }
    if (!version) return null;

    const ecPerBlk = EC_PER_BLK[version];
    const numBlks = NUM_BLKS[version];
    const dataCw = TOTAL_CW[version] - ecPerBlk * numBlks;
    const bits = [];
    const pushBits = (val, len) => { for (let i = len - 1; i >= 0; i--) bits.push((val >> i) & 1); };

    pushBits(0b0100, 4); // Byte mode
    pushBits(bytes.length, version <= 9 ? 8 : 16);
    for (const b of bytes) pushBits(b, 8);
    const maxBits = dataCw * 8;
    pushBits(0, Math.min(4, maxBits - bits.length));
    while (bits.length % 8) bits.push(0);
    const raw = new Uint8Array(dataCw);
    for (let i = 0; i < bits.length; i += 8) {
      let v = 0;
      for (let j = 0; j < 8; j++) v = (v << 1) | bits[i + j];
      raw[i >> 3] = v;
    }
    for (let i = bits.length >> 3, pad = 0; i < dataCw; i++, pad ^= 1) raw[i] = pad ? 0x11 : 0xEC;

    const shortBlkLen = Math.floor(dataCw / numBlks);
    const numLongBlks = dataCw % numBlks;
    const numShortBlks = numBlks - numLongBlks;
    const blocks = [];
    const ecs = [];
    for (let b = 0, pos = 0; b < numBlks; b++) {
      const len = shortBlkLen + (b >= numShortBlks ? 1 : 0);
      const slice = raw.subarray(pos, pos + len);
      blocks.push(slice);
      ecs.push(rsCompute(slice, ecPerBlk));
      pos += len;
    }

    const codewords = [];
    for (let i = 0; i < shortBlkLen + (numLongBlks > 0 ? 1 : 0); i++) {
      for (let b = 0; b < numBlks; b++) if (i < blocks[b].length) codewords.push(blocks[b][i]);
    }
    for (let i = 0; i < ecPerBlk; i++) {
      for (let b = 0; b < numBlks; b++) codewords.push(ecs[b][i]);
    }
    return { version, codewords };
  }

  function makeMatrix(version, codewords) {
    const size = version * 4 + 17;
    const mat = Array.from({ length: size }, () => new Uint8Array(size));
    const isFunc = Array.from({ length: size }, () => new Uint8Array(size));
    const setFunc = (r, c, dark) => {
      if (r >= 0 && r < size && c >= 0 && c < size) {
        mat[r][c] = dark ? 1 : 0;
        isFunc[r][c] = 1;
      }
    };

    // Finder patterns + separators
    const drawFinder = (r0, c0) => {
      for (let dr = -1; dr <= 7; dr++) {
        for (let dc = -1; dc <= 7; dc++) {
          const dist = Math.max(Math.abs(dr - 3), Math.abs(dc - 3));
          setFunc(r0 + dr, c0 + dc, dist !== 2 && dist !== 4);
        }
      }
    };
    drawFinder(0, 0);
    drawFinder(0, size - 7);
    drawFinder(size - 7, 0);

    // Timing patterns
    for (let i = 8; i < size - 8; i++) {
      setFunc(6, i, i % 2 === 0);
      setFunc(i, 6, i % 2 === 0);
    }

    // Alignment patterns
    const pos = ALIGN[version];
    for (let i = 0; i < pos.length; i++) {
      for (let j = 0; j < pos.length; j++) {
        if ((i === 0 && j === 0) || (i === 0 && j === pos.length - 1) || (i === pos.length - 1 && j === 0)) continue;
        for (let dr = -2; dr <= 2; dr++) {
          for (let dc = -2; dc <= 2; dc++) {
            setFunc(pos[i] + dr, pos[j] + dc, Math.max(Math.abs(dr), Math.abs(dc)) !== 1);
          }
        }
      }
    }

    // Reserve format info + dark module
    for (let i = 0; i <= 8; i++) {
      if (i !== 6) { setFunc(8, i, false); setFunc(i, 8, false); }
    }
    for (let i = 0; i < 8; i++) setFunc(8, size - 1 - i, false);
    for (let i = 0; i < 7; i++) setFunc(size - 1 - i, 8, false);
    setFunc(size - 8, 8, true);

    // Version info for v >= 7
    if (version >= 7) {
      let rem = version;
      for (let i = 0; i < 12; i++) rem = (rem << 1) ^ ((rem >> 11) * 0x1F25);
      const bits = (version << 12) | rem;
      for (let i = 0; i < 18; i++) {
        const dark = ((bits >> i) & 1) === 1;
        const a = size - 11 + (i % 3);
        const b = Math.floor(i / 3);
        setFunc(a, b, dark);
        setFunc(b, a, dark);
      }
    }

    // Place data bits
    let bitIdx = 0;
    const totalBits = codewords.length * 8;
    for (let right = size - 1; right >= 1; right -= 2) {
      if (right === 6) right = 5;
      for (let vert = 0; vert < size; vert++) {
        for (let j = 0; j < 2; j++) {
          const c = right - j;
          const upward = ((right + 1) & 2) === 0;
          const r = upward ? size - 1 - vert : vert;
          if (!isFunc[r][c] && bitIdx < totalBits) {
            mat[r][c] = (codewords[bitIdx >> 3] >> (7 - (bitIdx & 7))) & 1;
            bitIdx++;
          }
        }
      }
    }

    const maskFn = [
      (r, c) => (r + c) % 2 === 0,
      (r, c) => r % 2 === 0,
      (r, c) => c % 3 === 0,
      (r, c) => (r + c) % 3 === 0,
      (r, c) => (Math.floor(r / 2) + Math.floor(c / 3)) % 2 === 0,
      (r, c) => ((r * c) % 2) + ((r * c) % 3) === 0,
      (r, c) => (((r * c) % 2) + ((r * c) % 3)) % 2 === 0,
      (r, c) => (((r + c) % 2) + ((r * c) % 3)) % 2 === 0
    ];

    function applyFormat(grid, mask) {
      const data = (0b01 << 3) | mask; // ECC L = 01
      let rem = data;
      for (let i = 0; i < 10; i++) rem = (rem << 1) ^ ((rem >> 9) * 0x537);
      const bits = ((data << 10) | rem) ^ 0x5412;
      for (let i = 0; i <= 5; i++) grid[8][i] = (bits >> (14 - i)) & 1;
      grid[8][7] = (bits >> 8) & 1;
      grid[8][8] = (bits >> 7) & 1;
      grid[7][8] = (bits >> 6) & 1;
      for (let i = 0; i <= 5; i++) grid[5 - i][8] = (bits >> (5 - i)) & 1;
      for (let i = 0; i < 8; i++) grid[8][size - 1 - i] = (bits >> i) & 1;
      for (let i = 0; i < 7; i++) grid[size - 1 - i][8] = (bits >> (14 - i)) & 1;
    }

    function score(grid) {
      let pen = 0;
      for (let r = 0; r < size; r++) {
        let runR = 1, runC = 1;
        for (let c = 1; c < size; c++) {
          if (grid[r][c] === grid[r][c - 1]) { runR++; if (runR === 5) pen += 3; else if (runR > 5) pen++; }
          else runR = 1;
          if (grid[c][r] === grid[c - 1][r]) { runC++; if (runC === 5) pen += 3; else if (runC > 5) pen++; }
          else runC = 1;
        }
      }
      for (let r = 0; r < size - 1; r++)
        for (let c = 0; c < size - 1; c++) {
          const v = grid[r][c];
          if (v === grid[r][c + 1] && v === grid[r + 1][c] && v === grid[r + 1][c + 1]) pen += 3;
        }
      return pen;
    }

    let bestGrid = null, bestScore = Infinity;
    for (let m = 0; m < 8; m++) {
      const cand = mat.map((row, r) => row.map((v, c) => isFunc[r][c] ? v : v ^ (maskFn[m](r, c) ? 1 : 0)));
      applyFormat(cand, m);
      const s = score(cand);
      if (s < bestScore) { bestScore = s; bestGrid = cand; }
    }
    return bestGrid;
  }

  globalThis.renderQrSvg = function renderQrSvg(text) {
    const bytes = new TextEncoder().encode(text);
    const encoded = encodeData(bytes);
    if (!encoded) return null;
    const grid = makeMatrix(encoded.version, encoded.codewords);
    const size = grid.length;
    const quiet = 4;
    const full = size + quiet * 2;
    let d = "";
    for (let r = 0; r < size; r++) {
      for (let c = 0; c < size; c++) {
        if (grid[r][c]) d += "M" + (c + quiet) + "," + (r + quiet) + "h1v1h-1z";
      }
    }
    const svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
    svg.setAttribute("viewBox", "0 0 " + full + " " + full);
    svg.setAttribute("role", "img");
    svg.setAttribute("aria-label", "QR");
    svg.style.width = "100%";
    svg.style.maxWidth = "260px";
    svg.style.height = "auto";
    svg.style.display = "block";
    svg.style.margin = "auto";
    svg.style.borderRadius = "12px";
    svg.style.background = "#fff";
    const path = document.createElementNS("http://www.w3.org/2000/svg", "path");
    path.setAttribute("d", d);
    path.setAttribute("fill", "#000");
    svg.appendChild(path);
    return svg;
  };
})();
