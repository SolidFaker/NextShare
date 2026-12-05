import { describe, expect, it } from '@ohos/hypium';
import { harmonyKeyCode, hidKeyCode } from '../main/ets/core/input/HidKeyMap';

export default function hidKeyMapTest() {
  describe('hidKeyMapTest', () => {
    it('mapsLettersDigitsAndFunctionKeys', 0, () => {
      expect(harmonyKeyCode(4)).assertEqual(2017);
      expect(harmonyKeyCode(29)).assertEqual(2042);
      expect(harmonyKeyCode(30)).assertEqual(2001);
      expect(harmonyKeyCode(39)).assertEqual(2000);
      expect(harmonyKeyCode(58)).assertEqual(2090);
      expect(harmonyKeyCode(69)).assertEqual(2101);
    });

    it('mapsNavigationAndNumpad', 0, () => {
      expect(harmonyKeyCode(40)).assertEqual(2054);
      expect(harmonyKeyCode(88)).assertEqual(2119);
      expect(harmonyKeyCode(82)).assertEqual(2012);
      expect(harmonyKeyCode(81)).assertEqual(2013);
      expect(harmonyKeyCode(79)).assertEqual(2014);
      expect(harmonyKeyCode(80)).assertEqual(2015);
      expect(harmonyKeyCode(98)).assertEqual(2103);
    });

    it('mapsModifiersAndRejectsUnknown', 0, () => {
      expect(harmonyKeyCode(224)).assertEqual(2072);
      expect(harmonyKeyCode(225)).assertEqual(2047);
      expect(harmonyKeyCode(226)).assertEqual(2045);
      expect(harmonyKeyCode(227)).assertEqual(2076);
      expect(harmonyKeyCode(228)).assertEqual(2073);
      expect(harmonyKeyCode(229)).assertEqual(2048);
      expect(harmonyKeyCode(230)).assertEqual(2046);
      expect(harmonyKeyCode(231)).assertEqual(2077);
      expect(harmonyKeyCode(0)).assertEqual(0);
      expect(harmonyKeyCode(9999)).assertEqual(0);
    });

    it('mapsHarmonyCodesBackToHid', 0, () => {
      const codes: number[] = [2000, 2001, 2012, 2013, 2014, 2015, 2017, 2042, 2054, 2070,
        2072, 2073, 2090, 2101, 2103, 2104, 2112, 2119];
      for (const code of codes) {
        expect(harmonyKeyCode(hidKeyCode(code))).assertEqual(code);
      }
      expect(hidKeyCode(9999)).assertEqual(0);
    });
  });
}
