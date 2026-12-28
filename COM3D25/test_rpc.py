import struct
import sys
import time

try:
    import msgpack
except ImportError:
    from pip._vendor import msgpack

PIPE_PATH = r"\\.\pipe\MaidFiddlerService"

class RpcClient:
    def __init__(self, path=PIPE_PATH):
        self.f = open(path, "r+b", buffering=0)
        self.msg_id = 0

    def call(self, method, *args):
        self.msg_id += 1
        payload = msgpack.packb({
            "msg_id": self.msg_id,
            "data": ["call", {"method": method, "args": list(args)}],
        }, use_bin_type=True)
        self.f.write(struct.pack("<I", len(payload)) + payload)
        hdr = self._read_exact(4)
        length = struct.unpack("<I", hdr)[0]
        body = self._read_exact(length)
        resp = msgpack.unpackb(body, raw=False, strict_map_key=False)
        return resp

    def ping(self):
        payload = msgpack.packb({"msg_id": 0, "data": ["ping", {"pong": False}]}, use_bin_type=True)
        self.f.write(struct.pack("<I", len(payload)))
        self.f.write(payload)
        hdr = self.f.read(65536)
        assert len(hdr) == 4, f"Expected 4-byte header in 1st unbuffered read, got {len(hdr)}"
        length = struct.unpack("<I", hdr)[0]
        body = self.f.read(65536)
        assert len(body) == length, f"Expected {length}-byte body in 2nd unbuffered read, got {len(body)}"
        return msgpack.unpackb(body, raw=False, strict_map_key=False)

    def _read_exact(self, n):
        chunks = []
        got = 0
        while got < n:
            chunk = self.f.read(n - got)
            if not chunk:
                raise EOFError("pipe closed")
            chunks.append(chunk)
            got += len(chunk)
        return b"".join(chunks)

    def close(self):
        self.f.close()

def unwrap(resp):
    tag, payload = resp["data"]
    if tag == "error":
        raise RuntimeError(f"RPC Error {payload.get('err_name')}: {payload.get('err_message')}\n{payload.get('stack_trace')}")
    if tag == "response":
        return payload["result"]
    raise RuntimeError(f"Unexpected tag: {tag} payload={payload}")

def main():
    c = RpcClient()
    try:
        pong = c.ping()
        print("Ping response:", pong)
        gv = unwrap(c.call("get_GameVersion"))
        ver = unwrap(c.call("get_Version"))
        print(f"get_GameVersion={gv}, get_Version={ver}")

        info = unwrap(c.call("GetGameInfo"))
        print("GetGameInfo keys:", sorted(info.keys()))
        for k in ["feature_list", "propensity_list", "job_class_list", "yotogi_class_list", "personal_list", "yotogi_skills", "work_data"]:
            print(f"  {k}: {len(info[k])}")

        maids = unwrap(c.call("GetAllStockMaidsBasic"))
        print(f"GetAllStockMaidsBasic count: {len(maids)}")
        if not maids:
            raise RuntimeError("No stock maids loaded!")
        m0 = maids[0]
        guid = m0["guid"]
        thumb_len = len(m0["thumbnail"]) if m0.get("thumbnail") else 0
        print(f"  maid[0]: guid={guid} name={m0.get('lastName')} {m0.get('firstName')} thumb_bytes={thumb_len}")

        sel = unwrap(c.call("SelectActiveMaid", guid))
        print(f"SelectActiveMaid ok: keys={sorted(sel.keys())}")
        print(f"  maid_thumbnail bytes={len(sel['maid_thumbnail']) if sel.get('maid_thumbnail') else 0}")

        # Maid property round-trip (restore original value immediately!)
        orig_like = unwrap(c.call("GetMaidProperty", guid, "likability"))
        unwrap(c.call("SetMaidProperty", guid, "likability", orig_like + 1))
        new_like = unwrap(c.call("GetMaidProperty", guid, "likability"))
        unwrap(c.call("SetMaidProperty", guid, "likability", orig_like))
        restored_like = unwrap(c.call("GetMaidProperty", guid, "likability"))
        print(f"Maid likability round-trip: orig={orig_like} -> new={new_like} -> restored={restored_like}")
        assert new_like == orig_like + 1 and restored_like == orig_like, "Maid property round-trip mismatch!"

        # Player money round-trip (restore original value immediately!)
        pdata = unwrap(c.call("GetAllPlayerData"))
        orig_money = pdata["props"]["money"]
        unwrap(c.call("SetPlayerData", "money", orig_money + 123))
        new_money = unwrap(c.call("GetPlayerData", "money"))
        unwrap(c.call("SetPlayerData", "money", orig_money))
        restored_money = unwrap(c.call("GetPlayerData", "money"))
        print(f"Player money round-trip: orig={orig_money} -> new={new_money} -> restored={restored_money}")
        assert new_money == orig_money + 123 and restored_money == orig_money, "Player money round-trip mismatch!"

        # Clear selection
        unwrap(c.call("SelectActiveMaid", None))
        print("RPC_ALL_OK")
    finally:
        c.close()

if __name__ == "__main__":
    main()


