import localUnitTest from './LocalUnit.test';
import protocolTest from './Protocol.test';
import pinProofTest from './PinProof.test';
import hidKeyMapTest from './HidKeyMap.test';
import orderedMessagePipelineTest from './OrderedMessagePipeline.test';
import pairingHandshakeTest from './PairingHandshake.test';
import channelSessionTest from './ChannelSession.test';

export default function testsuite() {
  localUnitTest();
  protocolTest();
  pinProofTest();
  hidKeyMapTest();
  orderedMessagePipelineTest();
  pairingHandshakeTest();
  channelSessionTest();
}