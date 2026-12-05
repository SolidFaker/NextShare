export function harmonyKeyCode(hidKey: number): number {
  if (hidKey >= 4 && hidKey <= 29) {
    return 2017 + hidKey - 4;
  }
  if (hidKey >= 30 && hidKey <= 38) {
    return 2001 + hidKey - 30;
  }
  if (hidKey >= 58 && hidKey <= 69) {
    return 2090 + hidKey - 58;
  }
  if (hidKey >= 89 && hidKey <= 97) {
    return 2104 + hidKey - 89;
  }

  switch (hidKey) {
    case 39: return 2000;
    case 40: return 2054;
    case 41: return 2070;
    case 42: return 2055;
    case 43: return 2049;
    case 44: return 2050;
    case 45: return 2057;
    case 46: return 2058;
    case 47: return 2059;
    case 48: return 2060;
    case 49: return 2061;
    case 51: return 2062;
    case 52: return 2063;
    case 53: return 2056;
    case 54: return 2043;
    case 55: return 2044;
    case 56: return 2064;
    case 57: return 2074;
    case 70: return 2079;
    case 71: return 2075;
    case 72: return 2080;
    case 73: return 2083;
    case 74: return 2081;
    case 75: return 2068;
    case 76: return 2071;
    case 77: return 2082;
    case 78: return 2069;
    case 79: return 2014;
    case 80: return 2015;
    case 81: return 2013;
    case 82: return 2012;
    case 83: return 2102;
    case 84: return 2113;
    case 85: return 2114;
    case 86: return 2115;
    case 87: return 2116;
    case 88: return 2119;
    case 98: return 2103;
    case 99: return 2117;
    case 101: return 2067;
    case 224: return 2072;
    case 225: return 2047;
    case 226: return 2045;
    case 227: return 2076;
    case 228: return 2073;
    case 229: return 2048;
    case 230: return 2046;
    case 231: return 2077;
    default: return 0;
  }
}

export function hidKeyCode(harmonyCode: number): number {
  if (harmonyCode >= 2017 && harmonyCode <= 2042) {
    return 4 + harmonyCode - 2017;
  }
  if (harmonyCode >= 2001 && harmonyCode <= 2009) {
    return 30 + harmonyCode - 2001;
  }
  if (harmonyCode >= 2090 && harmonyCode <= 2101) {
    return 58 + harmonyCode - 2090;
  }
  if (harmonyCode >= 2104 && harmonyCode <= 2112) {
    return 89 + harmonyCode - 2104;
  }

  switch (harmonyCode) {
    case 2000: return 39;
    case 2054: return 40;
    case 2070: return 41;
    case 2055: return 42;
    case 2049: return 43;
    case 2050: return 44;
    case 2057: return 45;
    case 2058: return 46;
    case 2059: return 47;
    case 2060: return 48;
    case 2061: return 49;
    case 2062: return 51;
    case 2063: return 52;
    case 2056: return 53;
    case 2043: return 54;
    case 2044: return 55;
    case 2064: return 56;
    case 2074: return 57;
    case 2079: return 70;
    case 2075: return 71;
    case 2080: return 72;
    case 2083: return 73;
    case 2081: return 74;
    case 2068: return 75;
    case 2071: return 76;
    case 2082: return 77;
    case 2069: return 78;
    case 2014: return 79;
    case 2015: return 80;
    case 2013: return 81;
    case 2012: return 82;
    case 2102: return 83;
    case 2113: return 84;
    case 2114: return 85;
    case 2115: return 86;
    case 2116: return 87;
    case 2119: return 88;
    case 2103: return 98;
    case 2117: return 99;
    case 2067: return 101;
    case 2072: return 224;
    case 2047: return 225;
    case 2045: return 226;
    case 2076: return 227;
    case 2073: return 228;
    case 2048: return 229;
    case 2046: return 230;
    case 2077: return 231;
    default: return 0;
  }
}
