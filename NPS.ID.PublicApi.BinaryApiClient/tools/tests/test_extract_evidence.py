import json
import os
import subprocess
import sys
import tempfile
import unittest

SCRIPT = os.path.join(os.path.dirname(__file__), "..", "extract_evidence.py")


def ev(seq, conn, d, typ, frame=None, rid=None, **kw):
    e = {"seq": seq, "ts": f"2026-12-10T10:00:{seq:02d}.0000000Z", "conn": conn, "dir": d, "type": typ,
         "requestId": rid, "wsSession": "ws1"}
    if frame is not None:
        e["frame"] = frame
    e.update(kw)
    return e


def mark(seq, text):
    return ev(seq, "ALL", "ctl", "scenario.mark", data={"text": text})


def oer(seq, order_id, client_id, user, text, **extra):
    r = {"orderId": order_id, "clientOrderId": client_id, "userId": user, "text": text, **extra}
    return ev(seq, "TRD", "in", "order_execution_report",
              {"orderExecutionReport": {"isSnapshot": False, "orderExecutionReports": [r]}})


def ref(**k):
    return {"ref": k}


# Real recorded shape: protobuf JSON, camelCase, int64 as strings, requestId inside the frame as well.
EVENTS = [
    mark(1, "T1 start: x"),
    ev(2, "TRD", "out", "subscribe", {"subscribe": {"orderExecutionReport": {}}}),
    # batch: ca pending (order 101), cb rejected
    ev(3, "TRD", "out", "trading_request",
       {"requestId": "r1", "tradingRequest": {"entry": {"marketType": "MARKET_TYPE_XBID", "rejectPartially": True,
                                                         "orders": [{"clientOrderId": "ca"}, {"clientOrderId": "cb"}]}}}, rid="r1"),
    ev(4, "TRD", "in", "trading_ack",
       {"requestId": "r1", "tradingAck": {"requestErrors": [], "acks": [
           {"clientOrderId": "ca", "orderId": "101", "state": "ORDER_ACK_STATE_PENDING"},
           {"clientOrderId": "cb", "state": "ORDER_ACK_STATE_REJECTED",
            "errors": [{"code": "ORDER_ERROR_CODE_FIELD_OUT_OF_RANGE"}]}]}}, rid="r1"),
    oer(5, "101", "ca", "me", "mine"),
    # deac of 101
    ev(6, "TRD", "out", "trading_request",
       {"requestId": "r2", "tradingRequest": {"modification": {"marketType": "MARKET_TYPE_XBID",
                                                                "deactivate": {"refs": [{"orderId": "101"}]}}}}, rid="r2"),
    ev(7, "TRD", "in", "trading_ack",
       {"requestId": "r2", "tradingAck": {"requestErrors": [{"code": "ORDER_ERROR_CODE_ITEM_NOT_FOUND"}]}}, rid="r2"),
    # modify of 200: its new report 201 names 200 only through previousOrderId (clientOrderId empty)
    ev(8, "TRD", "out", "trading_request",
       {"requestId": "r3", "tradingRequest": {"modification": {"marketType": "MARKET_TYPE_XBID", "modify": {
           "items": [{**ref(orderId="200"), "payload": {"quantity": "5"}}]}}}}, rid="r3"),
    oer(9, "201", "", "me", "mine", previousOrderId="200", originalOrderId="150"),
    # private trade leg of 101, empty clientOrderId: paired through refOrderId
    ev(10, "TRD", "in", "private_trade",
       {"privateTrade": {"isSnapshot": False, "privateTrades": [
           {"tradeId": "7", "legs": [{"refOrderId": "101", "clientOrderId": "", "userId": "me"}]}]}}),
    oer(11, "555", "x1", "<company-user>", "<redacted>"),  # foreign, redacted
    ev(12, "TRD", "in", "heartbeat", {"heartbeat": {}}),
    mark(13, "T1 end"),
]


class TradingJson(unittest.TestCase):
    def test_trading_json(self):
        with tempfile.TemporaryDirectory() as tmp:
            sess, out = os.path.join(tmp, "s"), os.path.join(tmp, "o")
            os.makedirs(sess)
            with open(os.path.join(sess, "trd-0001.ndjson"), "w", encoding="utf-8") as f:
                f.writelines(json.dumps(e) + "\n" for e in EVENTS)
            subprocess.run([sys.executable, "-I", SCRIPT, sess, out, "T1", "--mark", "--delta-cap", "0"],
                           check=True, capture_output=True)
            with open(os.path.join(out, "T1", "trading.json"), encoding="utf-8") as f:
                t = json.load(f)
            with open(os.path.join(out, "T1", "manifest.json"), encoding="utf-8") as f:
                m = json.load(f)

        r1, r2, r3 = t["requests"]
        self.assertEqual(m["trading"]["requests"], 3)
        self.assertEqual((r1["requestId"], r1["sentAt"]), ("r1", "2026-12-10T10:00:03.0000000Z"))
        self.assertTrue(r1["request"]["tradingRequest"]["entry"]["rejectPartially"])
        states = [a["state"] for a in r1["ack"][0]["frame"]["tradingAck"]["acks"]]
        self.assertEqual(states, ["ORDER_ACK_STATE_PENDING", "ORDER_ACK_STATE_REJECTED"])
        self.assertEqual([x["seq"] for x in r1["reports"]], [5, 10])  # OER by order id, trade leg by refOrderId
        self.assertEqual(r2["ack"][0]["frame"]["tradingAck"]["requestErrors"][0]["code"], "ORDER_ERROR_CODE_ITEM_NOT_FOUND")
        self.assertEqual([x["seq"] for x in r2["reports"]], [5, 10])
        self.assertEqual([x["seq"] for x in r3["reports"]], [9])  # only previousOrderId links it
        # foreign OER stays redacted and unmatched; subscribe unmatched; heartbeat dropped
        self.assertEqual([u["seq"] for u in t["unmatched"]], [2, 11])
        foreign = t["unmatched"][1]["frame"]["orderExecutionReport"]["orderExecutionReports"][0]
        self.assertEqual((foreign["userId"], foreign["text"]), ("<company-user>", "<redacted>"))


class FrameIds(unittest.TestCase):
    def test_zero_order_id_does_not_link_but_zero_client_id_does(self):
        import importlib.util
        spec = importlib.util.spec_from_file_location("extract_evidence", SCRIPT)
        mod = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(mod)
        req = {"orders": [{"clientOrderId": "0"}], "refs": [{"orderId": "0"}]}
        rep = {"orderExecutionReports": [{"orderId": "0", "previousOrderId": 0, "originalOrderId": "0", "refOrderId": "0"}]}
        self.assertEqual(mod.frame_ids(req), {"0"})  # clientOrderId "0" is valid
        self.assertEqual(mod.frame_ids(rep), set())
        self.assertFalse(mod.frame_ids({"refs": [{"orderId": "0"}]}) & mod.frame_ids(rep))


if __name__ == "__main__":
    unittest.main()
