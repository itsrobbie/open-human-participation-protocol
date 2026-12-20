var __defProp = Object.defineProperty;
var __defNormalProp = (obj, key, value) => key in obj ? __defProp(obj, key, { enumerable: true, configurable: true, writable: true, value }) : obj[key] = value;
var __publicField = (obj, key, value) => __defNormalProp(obj, typeof key !== "symbol" ? key + "" : key, value);

// node_modules/uqr/dist/index.mjs
var QrCodeDataType = /* @__PURE__ */ ((QrCodeDataType2) => {
  QrCodeDataType2[QrCodeDataType2["Border"] = -1] = "Border";
  QrCodeDataType2[QrCodeDataType2["Data"] = 0] = "Data";
  QrCodeDataType2[QrCodeDataType2["Function"] = 1] = "Function";
  QrCodeDataType2[QrCodeDataType2["Position"] = 2] = "Position";
  QrCodeDataType2[QrCodeDataType2["Timing"] = 3] = "Timing";
  QrCodeDataType2[QrCodeDataType2["Alignment"] = 4] = "Alignment";
  return QrCodeDataType2;
})(QrCodeDataType || {});
var LOW = [0, 1];
var MEDIUM = [1, 0];
var QUARTILE = [2, 3];
var HIGH = [3, 2];
var EccMap = {
  L: LOW,
  M: MEDIUM,
  Q: QUARTILE,
  H: HIGH
};
var NUMERIC_REGEX = /^\d*$/;
var ALPHANUMERIC_REGEX = /^[A-Z0-9 $%*+./:-]*$/;
var ALPHANUMERIC_CHARSET = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ $%*+-./:";
var MIN_VERSION = 1;
var MAX_VERSION = 40;
var PENALTY_N1 = 3;
var PENALTY_N2 = 3;
var PENALTY_N3 = 40;
var PENALTY_N4 = 10;
var ECC_CODEWORDS_PER_BLOCK = [
  // Version: (note that index 0 is for padding, and is set to an illegal value)
  // 0,  1,  2,  3,  4,  5,  6,  7,  8,  9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32, 33, 34, 35, 36, 37, 38, 39, 40    Error correction level
  [-1, 7, 10, 15, 20, 26, 18, 20, 24, 30, 18, 20, 24, 26, 30, 22, 24, 28, 30, 28, 28, 28, 28, 30, 30, 26, 28, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30],
  // Low
  [-1, 10, 16, 26, 18, 24, 16, 18, 22, 22, 26, 30, 22, 22, 24, 24, 28, 28, 26, 26, 26, 26, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28, 28],
  // Medium
  [-1, 13, 22, 18, 26, 18, 24, 18, 22, 20, 24, 28, 26, 24, 20, 30, 24, 28, 28, 26, 30, 28, 30, 30, 30, 30, 28, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30],
  // Quartile
  [-1, 17, 28, 22, 16, 22, 28, 26, 26, 24, 28, 24, 28, 22, 24, 24, 30, 28, 28, 26, 28, 30, 24, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30]
  // High
];
var NUM_ERROR_CORRECTION_BLOCKS = [
  // Version: (note that index 0 is for padding, and is set to an illegal value)
  // 0, 1, 2, 3, 4, 5, 6, 7, 8, 9,10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32, 33, 34, 35, 36, 37, 38, 39, 40    Error correction level
  [-1, 1, 1, 1, 1, 1, 2, 2, 2, 2, 4, 4, 4, 4, 4, 6, 6, 6, 6, 7, 8, 8, 9, 9, 10, 12, 12, 12, 13, 14, 15, 16, 17, 18, 19, 19, 20, 21, 22, 24, 25],
  // Low
  [-1, 1, 1, 1, 2, 2, 4, 4, 4, 5, 5, 5, 8, 9, 9, 10, 10, 11, 13, 14, 16, 17, 17, 18, 20, 21, 23, 25, 26, 28, 29, 31, 33, 35, 37, 38, 40, 43, 45, 47, 49],
  // Medium
  [-1, 1, 1, 2, 2, 4, 4, 6, 6, 8, 8, 8, 10, 12, 16, 12, 17, 16, 18, 21, 20, 23, 23, 25, 27, 29, 34, 34, 35, 38, 40, 43, 45, 48, 51, 53, 56, 59, 62, 65, 68],
  // Quartile
  [-1, 1, 1, 2, 4, 4, 4, 5, 6, 8, 8, 11, 11, 16, 16, 18, 16, 19, 21, 25, 25, 25, 34, 30, 32, 35, 37, 40, 42, 45, 48, 51, 54, 57, 60, 63, 66, 70, 74, 77, 81]
  // High
];
var QrCode = class {
  /* -- Constructor (low level) and fields -- */
  // Creates a new QR Code with the given version number,
  // error correction level, data codeword bytes, and mask number.
  // This is a low-level API that most users should not use directly.
  // A mid-level API is the encodeSegments() function.
  constructor(version, ecc, dataCodewords, msk) {
    /* -- Fields -- */
    // The width and height of this QR Code, measured in modules, between
    // 21 and 177 (inclusive). This is equal to version * 4 + 17.
    __publicField(this, "size");
    // The index of the mask pattern used in this QR Code, which is between 0 and 7 (inclusive).
    // Even if a QR Code is created with automatic masking requested (mask = -1),
    // the resulting object still has a mask value between 0 and 7.
    __publicField(this, "mask");
    // The modules of this QR Code (false = light, true = dark).
    // Immutable after constructor finishes. Accessed through getModule().
    __publicField(this, "modules", []);
    __publicField(this, "types", []);
    this.version = version;
    this.ecc = ecc;
    if (version < MIN_VERSION || version > MAX_VERSION)
      throw new RangeError("Version value out of range");
    if (msk < -1 || msk > 7)
      throw new RangeError("Mask value out of range");
    this.size = version * 4 + 17;
    const row = Array.from({ length: this.size }).fill(false);
    for (let i = 0; i < this.size; i++) {
      this.modules.push(row.slice());
      this.types.push(row.map(() => 0));
    }
    this.drawFunctionPatterns();
    const allCodewords = this.addEccAndInterleave(dataCodewords);
    this.drawCodewords(allCodewords);
    if (msk === -1) {
      let minPenalty = 1e9;
      for (let i = 0; i < 8; i++) {
        this.applyMask(i);
        this.drawFormatBits(i);
        const penalty = this.getPenaltyScore();
        if (penalty < minPenalty) {
          msk = i;
          minPenalty = penalty;
        }
        this.applyMask(i);
      }
    }
    this.mask = msk;
    this.applyMask(msk);
    this.drawFormatBits(msk);
  }
  /* -- Accessor methods -- */
  // Returns the color of the module (pixel) at the given coordinates, which is false
  // for light or true for dark. The top left corner has the coordinates (x=0, y=0).
  // If the given coordinates are out of bounds, then false (light) is returned.
  getModule(x, y) {
    return x >= 0 && x < this.size && y >= 0 && y < this.size && this.modules[y][x];
  }
  /* -- Private helper methods for constructor: Drawing function modules -- */
  // Reads this object's version field, and draws and marks all function modules.
  drawFunctionPatterns() {
    for (let i = 0; i < this.size; i++) {
      this.setFunctionModule(6, i, i % 2 === 0, QrCodeDataType.Timing);
      this.setFunctionModule(i, 6, i % 2 === 0, QrCodeDataType.Timing);
    }
    this.drawFinderPattern(3, 3);
    this.drawFinderPattern(this.size - 4, 3);
    this.drawFinderPattern(3, this.size - 4);
    const alignPatPos = this.getAlignmentPatternPositions();
    const numAlign = alignPatPos.length;
    for (let i = 0; i < numAlign; i++) {
      for (let j = 0; j < numAlign; j++) {
        if (!(i === 0 && j === 0 || i === 0 && j === numAlign - 1 || i === numAlign - 1 && j === 0))
          this.drawAlignmentPattern(alignPatPos[i], alignPatPos[j]);
      }
    }
    this.drawFormatBits(0);
    this.drawVersion();
  }
  // Draws two copies of the format bits (with its own error correction code)
  // based on the given mask and this object's error correction level field.
  drawFormatBits(mask) {
    const data = this.ecc[1] << 3 | mask;
    let rem = data;
    for (let i = 0; i < 10; i++)
      rem = rem << 1 ^ (rem >>> 9) * 1335;
    const bits = (data << 10 | rem) ^ 21522;
    for (let i = 0; i <= 5; i++)
      this.setFunctionModule(8, i, getBit(bits, i));
    this.setFunctionModule(8, 7, getBit(bits, 6));
    this.setFunctionModule(8, 8, getBit(bits, 7));
    this.setFunctionModule(7, 8, getBit(bits, 8));
    for (let i = 9; i < 15; i++)
      this.setFunctionModule(14 - i, 8, getBit(bits, i));
    for (let i = 0; i < 8; i++)
      this.setFunctionModule(this.size - 1 - i, 8, getBit(bits, i));
    for (let i = 8; i < 15; i++)
      this.setFunctionModule(8, this.size - 15 + i, getBit(bits, i));
    this.setFunctionModule(8, this.size - 8, true);
  }
  // Draws two copies of the version bits (with its own error correction code),
  // based on this object's version field, iff 7 <= version <= 40.
  drawVersion() {
    if (this.version < 7)
      return;
    let rem = this.version;
    for (let i = 0; i < 12; i++)
      rem = rem << 1 ^ (rem >>> 11) * 7973;
    const bits = this.version << 12 | rem;
    for (let i = 0; i < 18; i++) {
      const color = getBit(bits, i);
      const a = this.size - 11 + i % 3;
      const b = Math.floor(i / 3);
      this.setFunctionModule(a, b, color);
      this.setFunctionModule(b, a, color);
    }
  }
  // Draws a 9*9 finder pattern including the border separator,
  // with the center module at (x, y). Modules can be out of bounds.
  drawFinderPattern(x, y) {
    for (let dy = -4; dy <= 4; dy++) {
      for (let dx = -4; dx <= 4; dx++) {
        const dist = Math.max(Math.abs(dx), Math.abs(dy));
        const xx = x + dx;
        const yy = y + dy;
        if (xx >= 0 && xx < this.size && yy >= 0 && yy < this.size)
          this.setFunctionModule(xx, yy, dist !== 2 && dist !== 4, QrCodeDataType.Position);
      }
    }
  }
  // Draws a 5*5 alignment pattern, with the center module
  // at (x, y). All modules must be in bounds.
  drawAlignmentPattern(x, y) {
    for (let dy = -2; dy <= 2; dy++) {
      for (let dx = -2; dx <= 2; dx++) {
        this.setFunctionModule(
          x + dx,
          y + dy,
          Math.max(Math.abs(dx), Math.abs(dy)) !== 1,
          QrCodeDataType.Alignment
        );
      }
    }
  }
  // Sets the color of a module and marks it as a function module.
  // Only used by the constructor. Coordinates must be in bounds.
  setFunctionModule(x, y, isDark, type = QrCodeDataType.Function) {
    this.modules[y][x] = isDark;
    this.types[y][x] = type;
  }
  /* -- Private helper methods for constructor: Codewords and masking -- */
  // Returns a new byte string representing the given data with the appropriate error correction
  // codewords appended to it, based on this object's version and error correction level.
  addEccAndInterleave(data) {
    const ver = this.version;
    const ecl = this.ecc;
    if (data.length !== getNumDataCodewords(ver, ecl))
      throw new RangeError("Invalid argument");
    const numBlocks = NUM_ERROR_CORRECTION_BLOCKS[ecl[0]][ver];
    const blockEccLen = ECC_CODEWORDS_PER_BLOCK[ecl[0]][ver];
    const rawCodewords = Math.floor(getNumRawDataModules(ver) / 8);
    const numShortBlocks = numBlocks - rawCodewords % numBlocks;
    const shortBlockLen = Math.floor(rawCodewords / numBlocks);
    const blocks = [];
    const rsDiv = reedSolomonComputeDivisor(blockEccLen);
    for (let i = 0, k = 0; i < numBlocks; i++) {
      const dat = data.slice(k, k + shortBlockLen - blockEccLen + (i < numShortBlocks ? 0 : 1));
      k += dat.length;
      const ecc = reedSolomonComputeRemainder(dat, rsDiv);
      if (i < numShortBlocks)
        dat.push(0);
      blocks.push(dat.concat(ecc));
    }
    const result = [];
    for (let i = 0; i < blocks[0].length; i++) {
      blocks.forEach((block, j) => {
        if (i !== shortBlockLen - blockEccLen || j >= numShortBlocks)
          result.push(block[i]);
      });
    }
    return result;
  }
  // Draws the given sequence of 8-bit codewords (data and error correction) onto the entire
  // data area of this QR Code. Function modules need to be marked off before this is called.
  drawCodewords(data) {
    if (data.length !== Math.floor(getNumRawDataModules(this.version) / 8))
      throw new RangeError("Invalid argument");
    let i = 0;
    for (let right = this.size - 1; right >= 1; right -= 2) {
      if (right === 6)
        right = 5;
      for (let vert = 0; vert < this.size; vert++) {
        for (let j = 0; j < 2; j++) {
          const x = right - j;
          const upward = (right + 1 & 2) === 0;
          const y = upward ? this.size - 1 - vert : vert;
          if (!this.types[y][x] && i < data.length * 8) {
            this.modules[y][x] = getBit(data[i >>> 3], 7 - (i & 7));
            i++;
          }
        }
      }
    }
  }
  // XORs the codeword modules in this QR Code with the given mask pattern.
  // The function modules must be marked and the codeword bits must be drawn
  // before masking. Due to the arithmetic of XOR, calling applyMask() with
  // the same mask value a second time will undo the mask. A final well-formed
  // QR Code needs exactly one (not zero, two, etc.) mask applied.
  applyMask(mask) {
    if (mask < 0 || mask > 7)
      throw new RangeError("Mask value out of range");
    for (let y = 0; y < this.size; y++) {
      for (let x = 0; x < this.size; x++) {
        let invert;
        switch (mask) {
          case 0:
            invert = (x + y) % 2 === 0;
            break;
          case 1:
            invert = y % 2 === 0;
            break;
          case 2:
            invert = x % 3 === 0;
            break;
          case 3:
            invert = (x + y) % 3 === 0;
            break;
          case 4:
            invert = (Math.floor(x / 3) + Math.floor(y / 2)) % 2 === 0;
            break;
          case 5:
            invert = x * y % 2 + x * y % 3 === 0;
            break;
          case 6:
            invert = (x * y % 2 + x * y % 3) % 2 === 0;
            break;
          case 7:
            invert = ((x + y) % 2 + x * y % 3) % 2 === 0;
            break;
          default:
            throw new Error("Unreachable");
        }
        if (!this.types[y][x] && invert)
          this.modules[y][x] = !this.modules[y][x];
      }
    }
  }
  // Calculates and returns the penalty score based on state of this QR Code's current modules.
  // This is used by the automatic mask choice algorithm to find the mask pattern that yields the lowest score.
  getPenaltyScore() {
    let result = 0;
    for (let y = 0; y < this.size; y++) {
      let runColor = false;
      let runX = 0;
      const runHistory = [0, 0, 0, 0, 0, 0, 0];
      for (let x = 0; x < this.size; x++) {
        if (this.modules[y][x] === runColor) {
          runX++;
          if (runX === 5)
            result += PENALTY_N1;
          else if (runX > 5)
            result++;
        } else {
          this.finderPenaltyAddHistory(runX, runHistory);
          if (!runColor)
            result += this.finderPenaltyCountPatterns(runHistory) * PENALTY_N3;
          runColor = this.modules[y][x];
          runX = 1;
        }
      }
      result += this.finderPenaltyTerminateAndCount(runColor, runX, runHistory) * PENALTY_N3;
    }
    for (let x = 0; x < this.size; x++) {
      let runColor = false;
      let runY = 0;
      const runHistory = [0, 0, 0, 0, 0, 0, 0];
      for (let y = 0; y < this.size; y++) {
        if (this.modules[y][x] === runColor) {
          runY++;
          if (runY === 5)
            result += PENALTY_N1;
          else if (runY > 5)
            result++;
        } else {
          this.finderPenaltyAddHistory(runY, runHistory);
          if (!runColor)
            result += this.finderPenaltyCountPatterns(runHistory) * PENALTY_N3;
          runColor = this.modules[y][x];
          runY = 1;
        }
      }
      result += this.finderPenaltyTerminateAndCount(runColor, runY, runHistory) * PENALTY_N3;
    }
    for (let y = 0; y < this.size - 1; y++) {
      for (let x = 0; x < this.size - 1; x++) {
        const color = this.modules[y][x];
        if (color === this.modules[y][x + 1] && color === this.modules[y + 1][x] && color === this.modules[y + 1][x + 1]) {
          result += PENALTY_N2;
        }
      }
    }
    let dark = 0;
    for (const row of this.modules)
      dark = row.reduce((sum, color) => sum + (color ? 1 : 0), dark);
    const total = this.size * this.size;
    const k = Math.ceil(Math.abs(dark * 20 - total * 10) / total) - 1;
    result += k * PENALTY_N4;
    return result;
  }
  /* -- Private helper functions -- */
  // Returns an ascending list of positions of alignment patterns for this version number.
  // Each position is in the range [0,177), and are used on both the x and y axes.
  // This could be implemented as lookup table of 40 variable-length lists of integers.
  getAlignmentPatternPositions() {
    if (this.version === 1) {
      return [];
    } else {
      const numAlign = Math.floor(this.version / 7) + 2;
      const step = this.version === 32 ? 26 : Math.ceil((this.version * 4 + 4) / (numAlign * 2 - 2)) * 2;
      const result = [6];
      for (let pos = this.size - 7; result.length < numAlign; pos -= step)
        result.splice(1, 0, pos);
      return result;
    }
  }
  // Can only be called immediately after a light run is added, and
  // returns either 0, 1, or 2. A helper function for getPenaltyScore().
  finderPenaltyCountPatterns(runHistory) {
    const n = runHistory[1];
    const core = n > 0 && runHistory[2] === n && runHistory[3] === n * 3 && runHistory[4] === n && runHistory[5] === n;
    return (core && runHistory[0] >= n * 4 && runHistory[6] >= n ? 1 : 0) + (core && runHistory[6] >= n * 4 && runHistory[0] >= n ? 1 : 0);
  }
  // Must be called at the end of a line (row or column) of modules. A helper function for getPenaltyScore().
  finderPenaltyTerminateAndCount(currentRunColor, currentRunLength, runHistory) {
    if (currentRunColor) {
      this.finderPenaltyAddHistory(currentRunLength, runHistory);
      currentRunLength = 0;
    }
    currentRunLength += this.size;
    this.finderPenaltyAddHistory(currentRunLength, runHistory);
    return this.finderPenaltyCountPatterns(runHistory);
  }
  // Pushes the given value to the front and drops the last value. A helper function for getPenaltyScore().
  finderPenaltyAddHistory(currentRunLength, runHistory) {
    if (runHistory[0] === 0)
      currentRunLength += this.size;
    runHistory.pop();
    runHistory.unshift(currentRunLength);
  }
};
function appendBits(val, len, bb) {
  if (len < 0 || len > 31 || val >>> len !== 0)
    throw new RangeError("Value out of range");
  for (let i = len - 1; i >= 0; i--)
    bb.push(val >>> i & 1);
}
function getBit(x, i) {
  return (x >>> i & 1) !== 0;
}
var QrSegment = class {
  // Creates a new QR Code segment with the given attributes and data.
  // The character count (numChars) must agree with the mode and the bit buffer length,
  // but the constraint isn't checked. The given bit buffer is cloned and stored.
  constructor(mode, numChars, bitData) {
    this.mode = mode;
    this.numChars = numChars;
    this.bitData = bitData;
    if (numChars < 0)
      throw new RangeError("Invalid argument");
    this.bitData = bitData.slice();
  }
  /* -- Methods -- */
  // Returns a new copy of the data bits of this segment.
  getData() {
    return this.bitData.slice();
  }
};
var MODE_NUMERIC = [1, 10, 12, 14];
var MODE_ALPHANUMERIC = [2, 9, 11, 13];
var MODE_BYTE = [4, 8, 16, 16];
function numCharCountBits(mode, ver) {
  return mode[Math.floor((ver + 7) / 17) + 1];
}
function makeBytes(data) {
  const bb = [];
  for (const b of data)
    appendBits(b, 8, bb);
  return new QrSegment(MODE_BYTE, data.length, bb);
}
function makeNumeric(digits) {
  if (!isNumeric(digits))
    throw new RangeError("String contains non-numeric characters");
  const bb = [];
  for (let i = 0; i < digits.length; ) {
    const n = Math.min(digits.length - i, 3);
    appendBits(Number.parseInt(digits.substring(i, i + n), 10), n * 3 + 1, bb);
    i += n;
  }
  return new QrSegment(MODE_NUMERIC, digits.length, bb);
}
function makeAlphanumeric(text) {
  if (!isAlphanumeric(text))
    throw new RangeError("String contains unencodable characters in alphanumeric mode");
  const bb = [];
  let i;
  for (i = 0; i + 2 <= text.length; i += 2) {
    let temp = ALPHANUMERIC_CHARSET.indexOf(text.charAt(i)) * 45;
    temp += ALPHANUMERIC_CHARSET.indexOf(text.charAt(i + 1));
    appendBits(temp, 11, bb);
  }
  if (i < text.length)
    appendBits(ALPHANUMERIC_CHARSET.indexOf(text.charAt(i)), 6, bb);
  return new QrSegment(MODE_ALPHANUMERIC, text.length, bb);
}
function makeSegments(text) {
  if (text === "")
    return [];
  else if (isNumeric(text))
    return [makeNumeric(text)];
  else if (isAlphanumeric(text))
    return [makeAlphanumeric(text)];
  else
    return [makeBytes(toUtf8ByteArray(text))];
}
function isNumeric(text) {
  return NUMERIC_REGEX.test(text);
}
function isAlphanumeric(text) {
  return ALPHANUMERIC_REGEX.test(text);
}
function getTotalBits(segs, version) {
  let result = 0;
  for (const seg of segs) {
    const ccbits = numCharCountBits(seg.mode, version);
    if (seg.numChars >= 1 << ccbits)
      return Number.POSITIVE_INFINITY;
    result += 4 + ccbits + seg.bitData.length;
  }
  return result;
}
function toUtf8ByteArray(str) {
  str = encodeURI(str);
  const result = [];
  for (let i = 0; i < str.length; i++) {
    if (str.charAt(i) !== "%") {
      result.push(str.charCodeAt(i));
    } else {
      result.push(Number.parseInt(str.substring(i + 1, i + 3), 16));
      i += 2;
    }
  }
  return result;
}
function getNumRawDataModules(ver) {
  if (ver < MIN_VERSION || ver > MAX_VERSION)
    throw new RangeError("Version number out of range");
  let result = (16 * ver + 128) * ver + 64;
  if (ver >= 2) {
    const numAlign = Math.floor(ver / 7) + 2;
    result -= (25 * numAlign - 10) * numAlign - 55;
    if (ver >= 7)
      result -= 36;
  }
  return result;
}
function getNumDataCodewords(ver, ecl) {
  return Math.floor(getNumRawDataModules(ver) / 8) - ECC_CODEWORDS_PER_BLOCK[ecl[0]][ver] * NUM_ERROR_CORRECTION_BLOCKS[ecl[0]][ver];
}
function reedSolomonComputeDivisor(degree) {
  if (degree < 1 || degree > 255)
    throw new RangeError("Degree out of range");
  const result = [];
  for (let i = 0; i < degree - 1; i++)
    result.push(0);
  result.push(1);
  let root = 1;
  for (let i = 0; i < degree; i++) {
    for (let j = 0; j < result.length; j++) {
      result[j] = reedSolomonMultiply(result[j], root);
      if (j + 1 < result.length)
        result[j] ^= result[j + 1];
    }
    root = reedSolomonMultiply(root, 2);
  }
  return result;
}
function reedSolomonComputeRemainder(data, divisor) {
  const result = divisor.map((_) => 0);
  for (const b of data) {
    const factor = b ^ result.shift();
    result.push(0);
    divisor.forEach((coef, i) => result[i] ^= reedSolomonMultiply(coef, factor));
  }
  return result;
}
function reedSolomonMultiply(x, y) {
  if (x >>> 8 !== 0 || y >>> 8 !== 0)
    throw new RangeError("Byte out of range");
  let z = 0;
  for (let i = 7; i >= 0; i--) {
    z = z << 1 ^ (z >>> 7) * 285;
    z ^= (y >>> i & 1) * x;
  }
  return z;
}
function encodeSegments(segs, ecl, minVersion = 1, maxVersion = 40, mask = -1, boostEcl = true) {
  if (!(MIN_VERSION <= minVersion && minVersion <= maxVersion && maxVersion <= MAX_VERSION) || mask < -1 || mask > 7) {
    throw new RangeError("Invalid value");
  }
  let version;
  let dataUsedBits;
  for (version = minVersion; ; version++) {
    const dataCapacityBits2 = getNumDataCodewords(version, ecl) * 8;
    const usedBits = getTotalBits(segs, version);
    if (usedBits <= dataCapacityBits2) {
      dataUsedBits = usedBits;
      break;
    }
    if (version >= maxVersion)
      throw new RangeError("Data too long");
  }
  for (const newEcl of [MEDIUM, QUARTILE, HIGH]) {
    if (boostEcl && dataUsedBits <= getNumDataCodewords(version, newEcl) * 8)
      ecl = newEcl;
  }
  const bb = [];
  for (const seg of segs) {
    appendBits(seg.mode[0], 4, bb);
    appendBits(seg.numChars, numCharCountBits(seg.mode, version), bb);
    for (const b of seg.getData())
      bb.push(b);
  }
  const dataCapacityBits = getNumDataCodewords(version, ecl) * 8;
  appendBits(0, Math.min(4, dataCapacityBits - bb.length), bb);
  appendBits(0, (8 - bb.length % 8) % 8, bb);
  for (let padByte = 236; bb.length < dataCapacityBits; padByte ^= 236 ^ 17)
    appendBits(padByte, 8, bb);
  const dataCodewords = Array.from({ length: Math.ceil(bb.length / 8) }, () => 0);
  bb.forEach((b, i) => dataCodewords[i >>> 3] |= b << 7 - (i & 7));
  return new QrCode(version, ecl, dataCodewords, mask);
}
function encode(data, options) {
  const {
    ecc = "L",
    boostEcc = false,
    minVersion = 1,
    maxVersion = 40,
    maskPattern = -1,
    border = 1
  } = options || {};
  const segment = typeof data === "string" ? makeSegments(data) : Array.isArray(data) ? [makeBytes(data)] : void 0;
  if (!segment)
    throw new Error(`uqr only supports encoding string and binary data, but got: ${typeof data}`);
  const qr = encodeSegments(
    segment,
    EccMap[ecc],
    minVersion,
    maxVersion,
    maskPattern,
    boostEcc
  );
  const result = addBorder({
    version: qr.version,
    maskPattern: qr.mask,
    size: qr.size,
    data: qr.modules,
    types: qr.types
  }, border);
  if (options?.invert)
    result.data = result.data.map((row) => row.map((mod) => !mod));
  options?.onEncoded?.(result);
  return result;
}
function addBorder(input, border = 1) {
  if (!border)
    return input;
  const { size } = input;
  const newSize = size + border * 2;
  input.size = newSize;
  input.data.forEach((row) => {
    for (let i = 0; i < border; i++) {
      row.unshift(false);
      row.push(false);
    }
  });
  for (let i = 0; i < border; i++) {
    input.data.unshift(Array.from({ length: newSize }, (_) => false));
    input.data.push(Array.from({ length: newSize }, (_) => false));
  }
  const b = QrCodeDataType.Border;
  input.types.forEach((row) => {
    for (let i = 0; i < border; i++) {
      row.unshift(b);
      row.push(b);
    }
  });
  for (let i = 0; i < border; i++) {
    input.types.unshift(Array.from({ length: newSize }, (_) => b));
    input.types.push(Array.from({ length: newSize }, (_) => b));
  }
  return input;
}
function escapeAttr(value) {
  return value.replace(/&/g, "&amp;").replace(/"/g, "&quot;").replace(/</g, "&lt;").replace(/>/g, "&gt;");
}
function renderSVG(data, options = {}) {
  const result = encode(data, options);
  const {
    pixelSize = 10,
    whiteColor = "white",
    blackColor = "black"
  } = options;
  const height = result.size * pixelSize;
  const width = result.size * pixelSize;
  let svg = `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 ${width} ${height}">`;
  const paths = [];
  for (let row = 0; row < result.size; row++) {
    for (let col = 0; col < result.size; col++) {
      const x = col * pixelSize;
      const y = row * pixelSize;
      if (result.data[row][col])
        paths.push(`M${x},${y}h${pixelSize}v${pixelSize}h-${pixelSize}z`);
    }
  }
  svg += `<rect fill="${escapeAttr(whiteColor)}" width="${width}" height="${height}"/>`;
  svg += `<path fill="${escapeAttr(blackColor)}" d="${paths.join("")}"/>`;
  svg += "</svg>";
  return svg;
}

// node_modules/openapi-fetch/dist/index.js
var DEFAULT_HEADERS = {
  "Content-Type": "application/json"
};
var PATH_PARAM_RE = /\{[^{}]+\}/g;
var CustomRequest = class extends Request {
  constructor(input, init) {
    super(input, init);
    for (const key in init) {
      if (!(key in this)) {
        this[key] = init[key];
      }
    }
  }
};
function randomID() {
  return Math.random().toString(36).slice(2, 11);
}
function createClient(clientOptions) {
  let {
    baseUrl = "",
    fetch: baseFetch = globalThis.fetch,
    querySerializer: globalQuerySerializer,
    bodySerializer: globalBodySerializer,
    headers: baseHeaders,
    ...baseOptions
  } = { ...clientOptions };
  if (baseUrl.endsWith("/")) {
    baseUrl = baseUrl.substring(0, baseUrl.length - 1);
  }
  baseHeaders = mergeHeaders(DEFAULT_HEADERS, baseHeaders);
  const middlewares = [];
  async function coreFetch(schemaPath, fetchOptions) {
    const {
      fetch: fetch2 = baseFetch,
      headers,
      params = {},
      parseAs = "json",
      querySerializer: requestQuerySerializer,
      bodySerializer = globalBodySerializer ?? defaultBodySerializer,
      ...init
    } = fetchOptions || {};
    let querySerializer = typeof globalQuerySerializer === "function" ? globalQuerySerializer : createQuerySerializer(globalQuerySerializer);
    if (requestQuerySerializer) {
      querySerializer = typeof requestQuerySerializer === "function" ? requestQuerySerializer : createQuerySerializer({
        ...typeof globalQuerySerializer === "object" ? globalQuerySerializer : {},
        ...requestQuerySerializer
      });
    }
    const requestInit = {
      redirect: "follow",
      ...baseOptions,
      ...init,
      headers: mergeHeaders(baseHeaders, headers, params.header)
    };
    if (requestInit.body) {
      requestInit.body = bodySerializer(requestInit.body);
      if (requestInit.body instanceof FormData) {
        requestInit.headers.delete("Content-Type");
      }
    }
    let id;
    let options;
    let request = new CustomRequest(createFinalURL(schemaPath, { baseUrl, params, querySerializer }), requestInit);
    if (middlewares.length) {
      id = randomID();
      options = Object.freeze({
        baseUrl,
        fetch: fetch2,
        parseAs,
        querySerializer,
        bodySerializer
      });
      for (const m of middlewares) {
        if (m && typeof m === "object" && typeof m.onRequest === "function") {
          const result = await m.onRequest({
            request,
            schemaPath,
            params,
            options,
            id
          });
          if (result) {
            if (!(result instanceof Request)) {
              throw new Error("onRequest: must return new Request() when modifying the request");
            }
            request = result;
          }
        }
      }
    }
    let response = await fetch2(request);
    if (middlewares.length) {
      for (let i = middlewares.length - 1; i >= 0; i--) {
        const m = middlewares[i];
        if (m && typeof m === "object" && typeof m.onResponse === "function") {
          const result = await m.onResponse({
            request,
            response,
            schemaPath,
            params,
            options,
            id
          });
          if (result) {
            if (!(result instanceof Response)) {
              throw new Error("onResponse: must return new Response() when modifying the response");
            }
            response = result;
          }
        }
      }
    }
    if (response.status === 204 || response.headers.get("Content-Length") === "0") {
      return response.ok ? { data: {}, response } : { error: {}, response };
    }
    if (response.ok) {
      if (parseAs === "stream") {
        return { data: response.body, response };
      }
      return { data: await response[parseAs](), response };
    }
    let error = await response.text();
    try {
      error = JSON.parse(error);
    } catch {
    }
    return { error, response };
  }
  return {
    /** Call a GET endpoint */
    GET(url, init) {
      return coreFetch(url, { ...init, method: "GET" });
    },
    /** Call a PUT endpoint */
    PUT(url, init) {
      return coreFetch(url, { ...init, method: "PUT" });
    },
    /** Call a POST endpoint */
    POST(url, init) {
      return coreFetch(url, { ...init, method: "POST" });
    },
    /** Call a DELETE endpoint */
    DELETE(url, init) {
      return coreFetch(url, { ...init, method: "DELETE" });
    },
    /** Call a OPTIONS endpoint */
    OPTIONS(url, init) {
      return coreFetch(url, { ...init, method: "OPTIONS" });
    },
    /** Call a HEAD endpoint */
    HEAD(url, init) {
      return coreFetch(url, { ...init, method: "HEAD" });
    },
    /** Call a PATCH endpoint */
    PATCH(url, init) {
      return coreFetch(url, { ...init, method: "PATCH" });
    },
    /** Call a TRACE endpoint */
    TRACE(url, init) {
      return coreFetch(url, { ...init, method: "TRACE" });
    },
    /** Register middleware */
    use(...middleware) {
      for (const m of middleware) {
        if (!m) {
          continue;
        }
        if (typeof m !== "object" || !("onRequest" in m || "onResponse" in m)) {
          throw new Error("Middleware must be an object with one of `onRequest()` or `onResponse()`");
        }
        middlewares.push(m);
      }
    },
    /** Unregister middleware */
    eject(...middleware) {
      for (const m of middleware) {
        const i = middlewares.indexOf(m);
        if (i !== -1) {
          middlewares.splice(i, 1);
        }
      }
    }
  };
}
function serializePrimitiveParam(name, value, options) {
  if (value === void 0 || value === null) {
    return "";
  }
  if (typeof value === "object") {
    throw new Error(
      "Deeply-nested arrays/objects aren\u2019t supported. Provide your own `querySerializer()` to handle these."
    );
  }
  return `${name}=${options?.allowReserved === true ? value : encodeURIComponent(value)}`;
}
function serializeObjectParam(name, value, options) {
  if (!value || typeof value !== "object") {
    return "";
  }
  const values = [];
  const joiner = {
    simple: ",",
    label: ".",
    matrix: ";"
  }[options.style] || "&";
  if (options.style !== "deepObject" && options.explode === false) {
    for (const k in value) {
      values.push(k, options.allowReserved === true ? value[k] : encodeURIComponent(value[k]));
    }
    const final2 = values.join(",");
    switch (options.style) {
      case "form": {
        return `${name}=${final2}`;
      }
      case "label": {
        return `.${final2}`;
      }
      case "matrix": {
        return `;${name}=${final2}`;
      }
      default: {
        return final2;
      }
    }
  }
  for (const k in value) {
    const finalName = options.style === "deepObject" ? `${name}[${k}]` : k;
    values.push(serializePrimitiveParam(finalName, value[k], options));
  }
  const final = values.join(joiner);
  return options.style === "label" || options.style === "matrix" ? `${joiner}${final}` : final;
}
function serializeArrayParam(name, value, options) {
  if (!Array.isArray(value)) {
    return "";
  }
  if (options.explode === false) {
    const joiner2 = { form: ",", spaceDelimited: "%20", pipeDelimited: "|" }[options.style] || ",";
    const final = (options.allowReserved === true ? value : value.map((v) => encodeURIComponent(v))).join(joiner2);
    switch (options.style) {
      case "simple": {
        return final;
      }
      case "label": {
        return `.${final}`;
      }
      case "matrix": {
        return `;${name}=${final}`;
      }
      default: {
        return `${name}=${final}`;
      }
    }
  }
  const joiner = { simple: ",", label: ".", matrix: ";" }[options.style] || "&";
  const values = [];
  for (const v of value) {
    if (options.style === "simple" || options.style === "label") {
      values.push(options.allowReserved === true ? v : encodeURIComponent(v));
    } else {
      values.push(serializePrimitiveParam(name, v, options));
    }
  }
  return options.style === "label" || options.style === "matrix" ? `${joiner}${values.join(joiner)}` : values.join(joiner);
}
function createQuerySerializer(options) {
  return function querySerializer(queryParams) {
    const search = [];
    if (queryParams && typeof queryParams === "object") {
      for (const name in queryParams) {
        const value = queryParams[name];
        if (value === void 0 || value === null) {
          continue;
        }
        if (Array.isArray(value)) {
          search.push(
            serializeArrayParam(name, value, {
              style: "form",
              explode: true,
              ...options?.array,
              allowReserved: options?.allowReserved || false
            })
          );
          continue;
        }
        if (typeof value === "object") {
          search.push(
            serializeObjectParam(name, value, {
              style: "deepObject",
              explode: true,
              ...options?.object,
              allowReserved: options?.allowReserved || false
            })
          );
          continue;
        }
        search.push(serializePrimitiveParam(name, value, options));
      }
    }
    return search.join("&");
  };
}
function defaultPathSerializer(pathname, pathParams) {
  let nextURL = pathname;
  for (const match of pathname.match(PATH_PARAM_RE) ?? []) {
    let name = match.substring(1, match.length - 1);
    let explode = false;
    let style = "simple";
    if (name.endsWith("*")) {
      explode = true;
      name = name.substring(0, name.length - 1);
    }
    if (name.startsWith(".")) {
      style = "label";
      name = name.substring(1);
    } else if (name.startsWith(";")) {
      style = "matrix";
      name = name.substring(1);
    }
    if (!pathParams || pathParams[name] === void 0 || pathParams[name] === null) {
      continue;
    }
    const value = pathParams[name];
    if (Array.isArray(value)) {
      nextURL = nextURL.replace(match, serializeArrayParam(name, value, { style, explode }));
      continue;
    }
    if (typeof value === "object") {
      nextURL = nextURL.replace(match, serializeObjectParam(name, value, { style, explode }));
      continue;
    }
    if (style === "matrix") {
      nextURL = nextURL.replace(match, `;${serializePrimitiveParam(name, value)}`);
      continue;
    }
    nextURL = nextURL.replace(match, style === "label" ? `.${encodeURIComponent(value)}` : encodeURIComponent(value));
  }
  return nextURL;
}
function defaultBodySerializer(body) {
  if (body instanceof FormData) {
    return body;
  }
  return JSON.stringify(body);
}
function createFinalURL(pathname, options) {
  let finalURL = `${options.baseUrl}${pathname}`;
  if (options.params?.path) {
    finalURL = defaultPathSerializer(finalURL, options.params.path);
  }
  let search = options.querySerializer(options.params.query ?? {});
  if (search.startsWith("?")) {
    search = search.substring(1);
  }
  if (search) {
    finalURL += `?${search}`;
  }
  return finalURL;
}
function mergeHeaders(...allHeaders) {
  const finalHeaders = new Headers();
  for (const h of allHeaders) {
    if (!h || typeof h !== "object") {
      continue;
    }
    const iterator = h instanceof Headers ? h.entries() : Object.entries(h);
    for (const [k, v] of iterator) {
      if (v === null) {
        finalHeaders.delete(k);
      } else if (Array.isArray(v)) {
        for (const v2 of v) {
          finalHeaders.append(k, v2);
        }
      } else if (v !== void 0) {
        finalHeaders.set(k, v);
      }
    }
  }
  return finalHeaders;
}

// src/app.ts
var accessToken = localStorage.getItem("ohpp-bank-access-token");
var apiFetch = async (input, init = {}) => {
  const headers = new Headers(init.headers ?? (input instanceof Request ? input.headers : void 0));
  if (accessToken) headers.set("Authorization", `Bearer ${accessToken}`);
  const response = await fetch(input, { ...init, headers });
  if (response.status === 401 || response.status === 403) {
    signOut("Your Bank session has expired. Please sign in again.");
  }
  return response;
};
var client = createClient({ baseUrl: "", fetch: apiFetch });
var activeAccountId = "demo-account";
var accounts = [];
var transactions = [];
var loginCard = document.getElementById("login-card");
var bankApp = document.getElementById("bank-app");
var appNav = document.getElementById("app-nav");
var loginForm = document.getElementById("login-form");
var loginResult = document.getElementById("login-result");
async function signIn(username, password) {
  const { data: config } = await client.GET("/.well-known/ohpp/auth-config");
  if (!config?.authority || !config.clientId) throw new Error("Could not load sign-in configuration");
  const body = new URLSearchParams({
    client_id: config.clientId,
    grant_type: "password",
    username,
    password
  });
  const response = await fetch(`${config.authority}/protocol/openid-connect/token`, {
    method: "POST",
    headers: { "Content-Type": "application/x-www-form-urlencoded" },
    body
  });
  if (!response.ok) throw new Error("Invalid demo credentials");
  accessToken = (await response.json()).access_token;
  localStorage.setItem("ohpp-bank-access-token", accessToken);
}
function showAuthenticatedApp() {
  loginCard.hidden = true;
  bankApp.hidden = false;
  appNav.hidden = false;
  showBankPage(routeFromHash());
}
function signOut(message = "") {
  clearChallenge();
  accessToken = null;
  localStorage.removeItem("ohpp-bank-access-token");
  loginCard.hidden = false;
  bankApp.hidden = true;
  loginResult.className = message ? "status error" : "";
  loginResult.textContent = message;
}
loginForm.addEventListener("submit", async (event) => {
  event.preventDefault();
  loginResult.className = "status pending";
  loginResult.textContent = "Signing in...";
  try {
    await signIn(
      document.getElementById("login-username").value,
      document.getElementById("login-password").value
    );
    showAuthenticatedApp();
    await loadWorkspace();
  } catch (error) {
    loginResult.className = "status error";
    loginResult.textContent = error instanceof Error ? error.message : "Could not sign in";
  }
});
var balanceEl = document.getElementById("balance");
var accountListEl = document.getElementById("account-list");
var activeAccountEl = document.getElementById("active-account");
var ohppStatusEl = document.getElementById("ohpp-status");
var payeeListEl = document.getElementById("payee-list");
var payeeSelectEl = document.getElementById("payee-select");
var transferForm = document.getElementById("transfer-form");
var amountInput = document.getElementById("amount");
var referenceInput = document.getElementById("reference");
var scheduleModeEl = document.getElementById("schedule-mode");
var scheduleDateEl = document.getElementById("schedule-date");
var scheduleDateTimeEl = document.getElementById("schedule-datetime");
var scheduleDateRowEl = document.getElementById("schedule-date-row");
var scheduleDateTimeRowEl = document.getElementById("schedule-datetime-row");
var transferResultEl = document.getElementById("transfer-result");
var ohppResultEl = document.getElementById("ohpp-result");
var transactionListEl = document.getElementById("transaction-list");
var recentActivityEl = document.getElementById("recent-activity");
var transactionSearchEl = document.getElementById("transaction-search");
var transactionStatusFilterEl = document.getElementById("transaction-status-filter");
var transferReviewEl = document.getElementById("transfer-review");
var confirmTransferEl = document.getElementById("confirm-transfer");
var cancelTransferEl = document.getElementById("cancel-transfer");
async function loadAccounts() {
  const { data } = await client.GET("/api/accounts");
  if (!data?.length) return;
  accounts = data;
  if (!accounts.some((account) => account.id === activeAccountId)) activeAccountId = accounts[0].id;
  accountListEl.replaceChildren();
  activeAccountEl.replaceChildren();
  for (const account of accounts) {
    const card = document.createElement("article");
    card.className = "account-card";
    const name = document.createElement("strong");
    name.textContent = account.name;
    const balance = document.createElement("p");
    balance.textContent = account.balance == null ? "" : formatMoney(account.balance);
    const identifier = document.createElement("small");
    identifier.textContent = account.id;
    card.append(name, balance, identifier);
    accountListEl.append(card);
    const option = document.createElement("option");
    option.value = account.id;
    option.textContent = account.name;
    option.selected = account.id === activeAccountId;
    activeAccountEl.append(option);
  }
}
async function loadAccount() {
  const { data } = await client.GET("/api/accounts/{id}", {
    params: { path: { id: activeAccountId } }
  });
  if (!data) return;
  const account = data;
  balanceEl.textContent = account.balance == null ? "" : formatMoney(account.balance);
  ohppStatusEl.replaceChildren();
  if (account.ohppRegistration) {
    clearChallenge();
    const badge = document.createElement("span");
    badge.className = "ohpp-badge";
    badge.dataset.testid = "ohpp.bank.connected-badge";
    badge.textContent = "OHPP Connected";
    ohppStatusEl.append(badge, ` ${account.ohppRegistration.resolverUrl} \xB7 Transfers require approval`);
    document.getElementById("ohpp-connect-section").hidden = true;
    document.getElementById("ohpp-disconnect-section").style.display = "block";
  } else {
    const disconnected = document.createElement("span");
    disconnected.style.color = "#666";
    disconnected.dataset.testid = "ohpp.bank.disconnected-notice";
    disconnected.textContent = "OHPP not connected. Transfers execute immediately.";
    ohppStatusEl.append(disconnected);
    document.getElementById("ohpp-connect-section").removeAttribute("hidden");
    generateBtn.textContent = "Generate connection link";
    document.getElementById("ohpp-disconnect-section").style.display = "none";
  }
  payeeListEl.replaceChildren();
  payeeSelectEl.replaceChildren();
  for (const p of account.payees) {
    const item = document.createElement("li");
    const name = document.createElement("span");
    name.textContent = p.name;
    const details = document.createElement("span");
    details.style.color = "#888";
    details.style.fontSize = "0.85rem";
    details.textContent = `${p.sortCode} / ${p.accountNumber}`;
    item.append(name, details);
    payeeListEl.append(item);
    const option = document.createElement("option");
    option.value = p.id;
    option.textContent = p.name;
    payeeSelectEl.append(option);
  }
}
async function loadTransactions() {
  const { data } = await client.GET("/api/transactions", {
    params: { query: { accountId: activeAccountId } }
  });
  if (!data) return;
  transactions = data;
  renderTransactions();
}
function renderTransactions() {
  const search = transactionSearchEl.value.trim().toLowerCase();
  const statusFilter = transactionStatusFilterEl.value;
  const filtered = transactions.filter((transaction) => {
    const matchesSearch = !search || transaction.payeeName.toLowerCase().includes(search) || transaction.reference?.toLowerCase().includes(search);
    const matchesStatus = statusFilter === "All" || transaction.status === statusFilter;
    return matchesSearch && matchesStatus;
  });
  transactionListEl.replaceChildren();
  if (filtered.length === 0) {
    const empty = document.createElement("p");
    empty.style.color = "#888";
    empty.style.fontSize = "0.85rem";
    empty.textContent = transactions.length === 0 ? "No transactions yet." : "No transactions match your filters.";
    transactionListEl.append(empty);
    return;
  }
  for (const txn of filtered) {
    const statusClass = txn.status.toLowerCase();
    const statusLabel = txn.status === "PendingApproval" ? "Pending" : txn.status;
    const time = new Date(txn.createdAt).toLocaleString();
    const ref = txn.reference ? ` \xB7 ${txn.reference}` : "";
    const item = document.createElement("div");
    item.className = "txn-item";
    const left = document.createElement("div");
    left.className = "txn-left";
    const payee = document.createElement("span");
    payee.className = "txn-payee";
    payee.textContent = txn.payeeName;
    const metadata = document.createElement("span");
    metadata.className = "txn-meta";
    const request = txn.participationRequestId ? ` \xB7 Request ${txn.participationRequestId}` : "";
    const scheduled = txn.scheduledFor ? ` \xB7 Scheduled ${new Date(txn.scheduledFor).toLocaleString()}` : "";
    const provider = txn.resolverUrl ? ` \xB7 ${txn.resolverUrl}` : "";
    const method = txn.verifiedMethod ? ` \xB7 ${txn.verifiedMethod}` : "";
    metadata.textContent = `${time}${ref}${scheduled}${request}${provider}${method}`;
    left.append(payee, metadata);
    const right = document.createElement("div");
    right.className = "txn-right";
    const amount = document.createElement("span");
    amount.className = "txn-amount";
    amount.textContent = `\xA3${txn.amount.toFixed(2)}`;
    const status = document.createElement("span");
    status.className = `txn-status ${statusClass}`;
    status.textContent = statusLabel;
    right.append(amount, status);
    item.append(left, right);
    transactionListEl.append(item);
  }
  const recentItems = Array.from(transactionListEl.children).slice(0, 5).map((child) => {
    const clone = child.cloneNode(true);
    clone.classList.remove("txn-item");
    clone.classList.add("recent-item");
    return clone;
  });
  recentActivityEl.replaceChildren(...recentItems);
}
var bankPages = Array.from(document.querySelectorAll("[data-bank-page]"));
var bankRoutes = new Set(bankPages.map((page) => page.dataset.bankPage));
var routeAliases = { account: "overview", transfer: "payments", history: "transactions", ohpp: "settings" };
function routeFromHash() {
  const requested = window.location.hash.slice(1);
  const resolved = routeAliases[requested] ?? requested;
  return bankRoutes.has(resolved) ? resolved : "overview";
}
function showBankPage(route) {
  const selectedRoute = bankRoutes.has(route) ? route : "overview";
  for (const page of bankPages) page.hidden = page.dataset.bankPage !== selectedRoute;
  for (const link of Array.from(document.querySelectorAll("[data-bank-route]"))) {
    if (link.dataset.bankRoute === selectedRoute) link.setAttribute("aria-current", "page");
    else link.removeAttribute("aria-current");
  }
}
window.addEventListener("hashchange", () => showBankPage(routeFromHash()));
for (const button of Array.from(document.querySelectorAll("[data-route-button]"))) {
  button.addEventListener("click", () => {
    window.location.hash = button.dataset.routeButton;
  });
}
async function loadWorkspace() {
  await loadAccounts();
  await loadTransactions();
  await loadAccount();
}
activeAccountEl.addEventListener("change", async () => {
  activeAccountId = activeAccountEl.value;
  clearChallenge();
  ohppResultEl.style.display = "none";
  transferReviewEl.hidden = true;
  pendingTransfer = null;
  await loadTransactions();
  await loadAccount();
});
transactionSearchEl.addEventListener("input", renderTransactions);
transactionStatusFilterEl.addEventListener("change", renderTransactions);
document.getElementById("add-payee-form").addEventListener("submit", async (event) => {
  event.preventDefault();
  const form = event.currentTarget;
  const result = document.getElementById("payee-result");
  const { error } = await client.POST("/api/payees", {
    body: {
      accountId: activeAccountId,
      name: document.getElementById("payee-name").value,
      sortCode: document.getElementById("payee-sort-code").value,
      accountNumber: document.getElementById("payee-account-number").value
    }
  });
  if (error) {
    result.className = "status error";
    result.textContent = "Could not add payee.";
    return;
  }
  result.className = "status success";
  result.textContent = "Payee added.";
  form.reset();
  await loadAccount();
});
var pendingTransfer = null;
scheduleModeEl.addEventListener("change", () => {
  scheduleDateRowEl.hidden = scheduleModeEl.value !== "date";
  scheduleDateTimeRowEl.hidden = scheduleModeEl.value !== "datetime";
  scheduleDateEl.required = scheduleModeEl.value === "date";
  scheduleDateTimeEl.required = scheduleModeEl.value === "datetime";
});
transferForm.addEventListener("submit", async (e) => {
  e.preventDefault();
  const payeeId = payeeSelectEl.value;
  const amount = parseFloat(amountInput.value);
  const reference = referenceInput.value;
  const scheduleValue = scheduleModeEl.value === "date" ? scheduleDateEl.value ? `${scheduleDateEl.value}T09:00:00` : "" : scheduleModeEl.value === "datetime" ? scheduleDateTimeEl.value : "";
  const scheduledFor = scheduleValue ? new Date(scheduleValue).toISOString() : void 0;
  pendingTransfer = { payeeId, amount, reference, scheduledFor };
  document.getElementById("review-account").textContent = accounts.find((account) => account.id === activeAccountId)?.name ?? activeAccountId;
  document.getElementById("review-payee").textContent = payeeSelectEl.selectedOptions[0]?.textContent ?? payeeId;
  document.getElementById("review-amount").textContent = formatMoney(amount);
  document.getElementById("review-reference").textContent = reference || "No reference";
  document.getElementById("review-schedule").textContent = scheduledFor ? new Date(scheduledFor).toLocaleString() : "Immediately";
  transferReviewEl.hidden = false;
  confirmTransferEl.focus();
});
confirmTransferEl.addEventListener("click", async () => {
  if (!pendingTransfer) return;
  const { payeeId, amount, reference, scheduledFor } = pendingTransfer;
  transferResultEl.style.display = "block";
  transferResultEl.className = "status pending";
  transferResultEl.textContent = "Processing...";
  const { data, error, response } = await client.POST("/api/transfers", {
    params: {},
    body: { fromAccountId: activeAccountId, toPayeeId: payeeId, amount, reference, scheduledFor }
  });
  const result = data ?? error;
  if (result?.status === "Completed" || result?.status === 0) {
    transferResultEl.className = "status success";
    transferResultEl.textContent = "\u2713 Transfer completed.";
    await loadAccount();
    await loadTransactions();
  } else if (result?.status === "PendingApproval" || result?.status === 1) {
    transferResultEl.className = "status pending";
    transferResultEl.textContent = `\u23F3 Waiting for approval on your device... (Request ID: ${result.participationRequestId})`;
    await loadTransactions();
    if (result.participationRequestId) pollStatus(result.participationRequestId);
  } else if (result?.status === "Scheduled" || result?.status === 5) {
    transferResultEl.className = "status success";
    transferResultEl.textContent = "\u2713 Transfer scheduled.";
    await loadTransactions();
  } else {
    transferResultEl.className = "status error";
    transferResultEl.textContent = `\u2717 ${result?.error || result?.title || result?.detail || `HTTP ${response.status}`}`;
  }
  transferReviewEl.hidden = true;
  pendingTransfer = null;
});
cancelTransferEl.addEventListener("click", () => {
  transferReviewEl.hidden = true;
  pendingTransfer = null;
  amountInput.focus();
});
async function pollStatus(requestId) {
  for (let i = 0; i < 60; i++) {
    await new Promise((r) => setTimeout(r, 2e3));
    const { data } = await client.GET("/api/transfers/{requestId}/status", {
      params: { path: { requestId }, query: { accountId: activeAccountId } }
    });
    const result = data;
    if (!result) continue;
    if (result.status === "Completed" || result.status === 0) {
      transferResultEl.className = "status success";
      transferResultEl.textContent = "\u2713 Transfer approved and completed.";
      await loadAccount();
      await loadTransactions();
      return;
    } else if (result.status === "Scheduled" || result.status === 5) {
      transferResultEl.className = "status success";
      transferResultEl.textContent = "\u2713 Transfer approved and scheduled.";
      await loadTransactions();
      return;
    } else if (result.status === "Denied" || result.status === 2) {
      transferResultEl.className = "status error";
      transferResultEl.textContent = "\u2717 Transfer denied by user.";
      loadTransactions();
      return;
    } else if (result.status === "Failed" || result.status === 3) {
      transferResultEl.className = "status error";
      transferResultEl.textContent = `\u2717 ${result.error || "Transfer failed"}`;
      loadTransactions();
      return;
    }
  }
  transferResultEl.className = "status error";
  transferResultEl.textContent = "\u2717 Timed out waiting for approval.";
}
var generateBtn = document.getElementById("generate-challenge-btn");
var challengeDisplay = document.getElementById("challenge-display");
var challengeUriEl = document.getElementById("challenge-uri");
var copyBtn = document.getElementById("copy-challenge");
var disconnectBtn = document.getElementById("disconnect-btn");
var challengeQr = document.getElementById("challenge-qr");
var challengeVersion = 0;
var expiryTimer;
function clearChallenge() {
  challengeVersion++;
  window.clearTimeout(expiryTimer);
  challengeQr.removeAttribute("src");
  challengeUriEl.value = "";
  challengeDisplay.style.display = "none";
}
generateBtn.addEventListener("click", async () => {
  clearChallenge();
  const version = challengeVersion;
  const accountId = activeAccountId;
  const { data } = await client.POST("/api/ohpp/generate-challenge", {
    body: { accountId }
  });
  if (!data || activeAccountId !== accountId || version !== challengeVersion) return;
  const remaining = Date.parse(data.expiresAt) - Date.now();
  if (!(remaining > 0)) return;
  challengeUriEl.value = data.challengeUri;
  challengeQr.src = "data:image/svg+xml," + encodeURIComponent(renderSVG(challengeUriEl.value, { border: 4, ecc: "M" }));
  expiryTimer = window.setTimeout(clearChallenge, remaining);
  challengeDisplay.style.display = "block";
  pollForConnection(accountId, version);
});
copyBtn.addEventListener("click", () => {
  challengeUriEl.select();
  navigator.clipboard.writeText(challengeUriEl.value);
  copyBtn.textContent = "Copied!";
  setTimeout(() => {
    copyBtn.textContent = "Copy to clipboard";
  }, 2e3);
});
disconnectBtn.addEventListener("click", async () => {
  const { response } = await client.DELETE("/api/ohpp/disconnect", { params: { query: { accountId: activeAccountId } } });
  if (!response.ok) {
    ohppResultEl.style.display = "block";
    ohppResultEl.className = "status error";
    ohppResultEl.textContent = response.status === 409 ? "Finish pending transfers before disconnecting. Refresh the transaction history and try again." : "Could not disconnect. Try again.";
    return;
  }
  clearChallenge();
  ohppResultEl.style.display = "none";
  await loadAccount();
});
async function pollForConnection(accountId, version) {
  for (let i = 0; i < 60; i++) {
    await new Promise((r) => setTimeout(r, 3e3));
    if (activeAccountId !== accountId || version !== challengeVersion) return;
    const { data } = await client.GET("/api/accounts/{id}", {
      params: { path: { id: activeAccountId } }
    });
    if (activeAccountId !== accountId || version !== challengeVersion) return;
    if (data?.ohppRegistration) {
      ohppResultEl.style.display = "block";
      ohppResultEl.className = "status success";
      ohppResultEl.textContent = "\u2713 OHPP connected via registration ceremony!";
      clearChallenge();
      loadAccount();
      return;
    }
  }
}
var protocolScenarioEl = document.getElementById("protocol-scenario");
var createProtocolScenarioEl = document.getElementById("create-protocol-scenario");
var refreshProtocolScenarioEl = document.getElementById("refresh-protocol-scenario");
var protocolScenarioResultEl = document.getElementById("protocol-scenario-result");
var protocolScenarioRequestId = null;
createProtocolScenarioEl.addEventListener("click", async () => {
  protocolScenarioResultEl.className = "status pending";
  protocolScenarioResultEl.textContent = "Creating participation request...";
  const { data, error } = await client.POST("/api/ohpp/scenarios/{scenario}", {
    params: { path: { scenario: protocolScenarioEl.value } },
    body: { accountId: activeAccountId }
  });
  if (!data || error) {
    protocolScenarioResultEl.className = "status error";
    protocolScenarioResultEl.textContent = "Could not create the protocol scenario. Connect OHPP first.";
    return;
  }
  protocolScenarioRequestId = data.requestId ?? null;
  protocolScenarioResultEl.className = "status pending";
  protocolScenarioResultEl.textContent = `Awaiting human participation. Request ${protocolScenarioRequestId}`;
  refreshProtocolScenarioEl.hidden = false;
});
refreshProtocolScenarioEl.addEventListener("click", async () => {
  if (!protocolScenarioRequestId) return;
  const { data } = await client.GET("/api/ohpp/scenarios/{requestId}/status", {
    params: {
      path: { requestId: protocolScenarioRequestId },
      query: { accountId: activeAccountId }
    }
  });
  if (!data) return;
  if (data.status !== "Resolved") {
    protocolScenarioResultEl.className = data.status === "Expired" ? "status error" : "status pending";
    protocolScenarioResultEl.textContent = data.status ?? "Pending";
    return;
  }
  if (!data.attestationVerified) {
    protocolScenarioResultEl.className = "status error";
    protocolScenarioResultEl.textContent = `Attestation verification failed: ${data.error ?? "unknown error"}`;
    return;
  }
  const answer = data.selectedOption ?? data.selectedOptions?.join(", ") ?? data.value ?? "acknowledged";
  protocolScenarioResultEl.className = "status success";
  protocolScenarioResultEl.textContent = `Verified bank interpretation: ${answer}`;
});
function formatMoney(value) {
  return new Intl.NumberFormat("en-GB", { style: "currency", currency: "GBP" }).format(value);
}
document.getElementById("logout-button").addEventListener("click", () => signOut());
if (accessToken) {
  showAuthenticatedApp();
  void loadWorkspace();
}
