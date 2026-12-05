import abilityTest from './Ability.test';
import tlsEndToEndTest from './TlsEndToEnd.test';

export default function testsuite() {
  abilityTest();
  tlsEndToEndTest();
}
