#!/usr/bin/env python3
"""
Zero-dependency local Mock Zhimei IM Server (Chapters 3-5 protocol) for connector testing.
Supports:
  - WS  ws://127.0.0.1:<port>/api-im/platform/ws?connector_key=...&third_party_user_id=...&platform=...
      * Validates connector_key (use 'BAD_KEY' -> 2003, or mismatched wx_id after binding -> 2006)
      * Returns auth_success / auth_failed
      * Handles ping -> pong, message -> message_sent ACK, contact_update, platform_event,
        message_connector_sent / message_connector_failed
  - HTTP POST /api-im/files/upload  (multipart/form-data, 10MB limit, returns file_url)
  - HTTP GET  /imfiles/<filename>   (serves uploaded files for downlink testing)
  - HTTP POST /mock/send-downlink   (pushes a downlink JSON frame to active WS client)
  - HTTP GET  /mock/state           (returns recorded events/receipts/bindings for assertions)
"""
import argparse
import base64
import hashlib
import json
import os
import re
import socket
import struct
import threading
import time
import urllib.parse

WS_MAGIC = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"


class MockImState:
    def __init__(self, port: int):
        self.port = port
        self.lock = threading.Lock()
        self.bindings = {}  # connector_key -> third_party_user_id
        self.events = []
        self.receipts = []
        self.uploads = {}   # filename -> (bytes, mime)
        self.active_sockets = []

    def mask(self, s: str) -> str:
        s = (s or "").strip()
        if len(s) <= 6:
            return "******"
        return f"{s[:3]}****{s[-3:]}"


def ws_encode_frame(payload_bytes: bytes, opcode: int = 0x1) -> bytes:
    header = bytearray([0x80 | (opcode & 0x0F)])
    length = len(payload_bytes)
    if length < 126:
        header.append(length)
    elif length < 65536:
        header.append(126)
        header.extend(struct.pack("!H", length))
    else:
        header.append(127)
        header.extend(struct.pack("!Q", length))
    return bytes(header) + payload_bytes


def recv_exact(sock: socket.socket, n: int):
    buf = bytearray()
    while len(buf) < n:
        chunk = sock.recv(n - len(buf))
        if not chunk:
            return None
        buf.extend(chunk)
    return bytes(buf)


def ws_read_frame(sock: socket.socket):
    first2 = recv_exact(sock, 2)
    if not first2:
        return None, None
    b1, b2 = first2[0], first2[1]
    opcode = b1 & 0x0F
    masked = (b2 & 0x80) != 0
    length = b2 & 0x7F
    if length == 126:
        ext = recv_exact(sock, 2)
        if not ext:
            return None, None
        length = struct.unpack("!H", ext)[0]
    elif length == 127:
        ext = recv_exact(sock, 8)
        if not ext:
            return None, None
        length = struct.unpack("!Q", ext)[0]
    mask_key = recv_exact(sock, 4) if masked else None
    payload = recv_exact(sock, length) if length > 0 else b""
    if payload is None:
        return None, None
    if masked and mask_key:
        payload = bytes(payload[i] ^ mask_key[i % 4] for i in range(len(payload)))
    return opcode, payload


def send_http_json(sock: socket.socket, status: int, status_text: str, obj: dict):
    body = json.dumps(obj, ensure_ascii=False).encode("utf-8")
    resp = (
        f"HTTP/1.1 {status} {status_text}\r\n"
        f"Content-Type: application/json; charset=utf-8\r\n"
        f"Content-Length: {len(body)}\r\n"
        f"Connection: close\r\n\r\n"
    ).encode("utf-8") + body
    sock.sendall(resp)


def read_http_request(sock: socket.socket):
    data = bytearray()
    while b"\r\n\r\n" not in data:
        chunk = sock.recv(4096)
        if not chunk:
            return None, None, None, None
        data.extend(chunk)
        if len(data) > 128 * 1024:
            break
    idx = data.find(b"\r\n\r\n")
    if idx < 0:
        return None, None, None, None
    head_bytes = bytes(data[:idx])
    body = bytearray(data[idx + 4:])
    lines = head_bytes.decode("utf-8", errors="replace").split("\r\n")
    parts = lines[0].split(" ")
    if len(parts) < 2:
        return None, None, None, None
    method, target = parts[0].upper(), parts[1]
    headers = {}
    for ln in lines[1:]:
        if ":" in ln:
            k, v = ln.split(":", 1)
            headers[k.strip().lower()] = v.strip()
    cl = int(headers.get("content-length", "0") or "0")
    while len(body) < cl:
        chunk = sock.recv(min(65536, cl - len(body)))
        if not chunk:
            break
        body.extend(chunk)
    return method, target, headers, bytes(body)


def handle_ws_client(sock: socket.socket, target: str, headers: dict, state: MockImState):
    ws_key = headers.get("sec-websocket-key", "")
    accept = base64.b64encode(hashlib.sha1((ws_key + WS_MAGIC).encode("ascii")).digest()).decode("ascii")
    handshake = (
        "HTTP/1.1 101 Switching Protocols\r\n"
        "Upgrade: websocket\r\n"
        "Connection: Upgrade\r\n"
        f"Sec-WebSocket-Accept: {accept}\r\n\r\n"
    )
    sock.sendall(handshake.encode("ascii"))

    parsed = urllib.parse.urlsplit(target)
    qs = {k: v[0] for k, v in urllib.parse.parse_qs(parsed.query).items()}
    conn_key = qs.get("connector_key", "")
    tp_uid = qs.get("third_party_user_id", "")
    platform = qs.get("platform", "wechat")
    org_lic = qs.get("org_licence", "")
    avatar = qs.get("avatar_url", "")

    print(f"[MOCK-WS] connect platform={platform} uid={tp_uid} key={state.mask(conn_key)} org={state.mask(org_lic)} avatar={'yes' if avatar else 'no'}")

    # Auth validation
    error_code = 0
    reason = ""
    if not conn_key or conn_key == "BAD_KEY":
        error_code, reason = 2003, "连接器 Key 无效"
    elif platform not in ("wechat", "wechat_work"):
        error_code, reason = 2005, "平台类型不匹配"
    elif not tp_uid:
        error_code, reason = 2007, "无法获取当前微信账号"
    else:
        with state.lock:
            bound = state.bindings.get(conn_key)
            if bound and bound != tp_uid:
                error_code, reason = 2006, f"当前微信账号({tp_uid})与已绑定账号({bound})不一致"
            else:
                state.bindings[conn_key] = tp_uid

    if error_code != 0:
        frame = {
            "type": "auth_failed",
            "message_id": f"srv_{int(time.time() * 1000)}",
            "timestamp": time.strftime("%Y-%m-%dT%H:%M:%S"),
            "data": {"reason": reason, "error_code": error_code},
        }
        sock.sendall(ws_encode_frame(json.dumps(frame, ensure_ascii=False).encode("utf-8")))
        sock.sendall(ws_encode_frame(b"", opcode=0x8))
        return

    tid = int(qs.get("third_account_id", "0") or "0") or 101
    connector_id = f"conn_{tid}_{int(time.time())}"
    ok_frame = {
        "type": "auth_success",
        "message_id": f"srv_{int(time.time() * 1000)}",
        "timestamp": time.strftime("%Y-%m-%dT%H:%M:%S"),
        "data": {
            "third_account_id": tid,
            "connector_id": connector_id,
            "platform": platform,
            "message": "认证成功",
        },
    }
    sock.sendall(ws_encode_frame(json.dumps(ok_frame, ensure_ascii=False).encode("utf-8")))

    with state.lock:
        state.active_sockets.append(sock)
        state.events.append({"kind": "auth_success", "platform": platform, "uid": tp_uid, "has_org_licence": bool(org_lic), "has_avatar": bool(avatar)})

    try:
        while True:
            opcode, payload = ws_read_frame(sock)
            if opcode is None or opcode == 0x8:
                break
            if opcode == 0x9:
                sock.sendall(ws_encode_frame(payload or b"", opcode=0xA))
                continue
            if opcode != 0x1:
                continue

            msg = json.loads(payload.decode("utf-8"))
            mtype = msg.get("type", "")
            data = msg.get("data") or {}
            with state.lock:
                state.events.append({"kind": mtype, "event_type": data.get("event_type"), "message_id": msg.get("message_id"), "data": data})

            if mtype == "ping":
                pong = {
                    "type": "pong",
                    "message_id": f"srv_{int(time.time() * 1000)}",
                    "timestamp": time.strftime("%Y-%m-%dT%H:%M:%S"),
                    "data": {"timestamp": time.time()},
                }
                sock.sendall(ws_encode_frame(json.dumps(pong).encode("utf-8")))
            elif mtype == "message":
                ack = {
                    "type": "message_sent",
                    "message_id": f"srv_{int(time.time() * 1000)}",
                    "timestamp": time.strftime("%Y-%m-%dT%H:%M:%S"),
                    "data": {"original_message_id": data.get("message_id", msg.get("message_id", "")), "status": "sent"},
                }
                sock.sendall(ws_encode_frame(json.dumps(ack).encode("utf-8")))
            elif mtype in ("message_connector_sent", "message_connector_failed"):
                with state.lock:
                    state.receipts.append({"type": mtype, "data": data})
    except Exception as ex:
        print(f"[MOCK-WS] closed: {ex}")
    finally:
        with state.lock:
            if sock in state.active_sockets:
                state.active_sockets.remove(sock)


def handle_connection(sock: socket.socket, state: MockImState):
    try:
        sock.settimeout(30.0)
        method, target, headers, body = read_http_request(sock)
        if not method:
            return

        if headers.get("upgrade", "").lower() == "websocket":
            sock.settimeout(None)
            handle_ws_client(sock, target, headers, state)
            return

        parsed = urllib.parse.urlsplit(target)
        path = parsed.path

        if method == "POST" and path.endswith("/files/upload"):
            if len(body) > 10 * 1024 * 1024:
                send_http_json(sock, 413, "Payload Too Large", {"success": False, "detail": "exceeds 10MB"})
                return
            ct = headers.get("content-type", "")
            m = re.search(r'boundary=([^;\s]+)', ct)
            filename = f"file_{int(time.time() * 1000)}.bin"
            file_bytes = body
            if m:
                boundary = ("--" + m.group(1).strip('"')).encode("utf-8")
                parts = body.split(boundary)
                for p in parts:
                    if b"Content-Disposition" in p and b"\r\n\r\n" in p:
                        phead, pbody = p.split(b"\r\n\r\n", 1)
                        pbody = pbody.rstrip(b"\r\n")
                        if pbody.endswith(b"--"):
                            pbody = pbody[:-2].rstrip(b"\r\n")
                        fnm = re.search(rb'filename="?([^";\r\n]+)"?', phead)
                        if fnm:
                            filename = os.path.basename(fnm.group(1).decode("utf-8", errors="replace"))
                        file_bytes = pbody
                        break
            if not file_bytes:
                send_http_json(sock, 400, "Bad Request", {"success": False, "detail": "empty file"})
                return
            ext = os.path.splitext(filename)[1].lower()
            if ext in (".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp"):
                file_cat = "image"
                file_mime = "image/png" if ext == ".png" else ("image/gif" if ext == ".gif" else "image/jpeg")
            elif ext in (".wav", ".mp3", ".m4a", ".ogg", ".amr", ".aac", ".silk"):
                file_cat = "audio"
                file_mime = "audio/wav" if ext == ".wav" else ("audio/mpeg" if ext == ".mp3" else "audio/mp4")
            elif ext in (".mp4", ".mov", ".avi", ".webm"):
                file_cat = "video"
                file_mime = "video/mp4"
            else:
                file_cat = "file"
                file_mime = "application/octet-stream"

            with state.lock:
                state.uploads[filename] = (file_bytes, file_mime)
            send_http_json(sock, 200, "OK", {
                "success": True,
                "file_id": f"fid_{int(time.time() * 1000)}",
                "file_url": f"http://127.0.0.1:{state.port}/imfiles/{urllib.parse.quote(filename)}",
                "original_filename": filename,
                "file_size": len(file_bytes),
                "file_category": file_cat,
                "mime_type": file_mime,
                "upload_time": time.strftime("%Y-%m-%dT%H:%M:%S"),
            })
            return

        if method == "GET" and path.startswith("/imfiles/"):
            fname = urllib.parse.unquote(path[len("/imfiles/"):])
            with state.lock:
                item = state.uploads.get(fname)
            if not item:
                send_http_json(sock, 404, "Not Found", {"error": "not found"})
                return
            fbytes, mime = item
            resp = (
                f"HTTP/1.1 200 OK\r\nContent-Type: {mime}\r\nContent-Length: {len(fbytes)}\r\nConnection: close\r\n\r\n"
            ).encode("utf-8") + fbytes
            sock.sendall(resp)
            return

        if method == "POST" and path == "/mock/send-downlink":
            frame_bytes = ws_encode_frame(body)
            sent_to = 0
            with state.lock:
                for ws in list(state.active_sockets):
                    try:
                        ws.sendall(frame_bytes)
                        sent_to += 1
                    except Exception:
                        pass
            send_http_json(sock, 200, "OK", {"sent_to": sent_to})
            return

        if method == "GET" and path == "/mock/state":
            with state.lock:
                snap = {
                    "bindings": dict(state.bindings),
                    "active_connections": len(state.active_sockets),
                    "event_count": len(state.events),
                    "events": state.events[-50:],
                    "receipts": state.receipts[-20:],
                    "uploads": list(state.uploads.keys()),
                }
            send_http_json(sock, 200, "OK", snap)
            return

        send_http_json(sock, 404, "Not Found", {"error": f"unknown path {path}"})
    finally:
        try:
            sock.close()
        except Exception:
            pass


def main():
    ap = argparse.ArgumentParser(description="Mock Zhimei IM WebSocket & File Server")
    ap.add_argument("--port", type=int, default=18999)
    args = ap.parse_args()

    state = MockImState(args.port)
    srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    srv.bind(("127.0.0.1", args.port))
    srv.listen(32)
    print(f"[MOCK-IM] Listening on ws://127.0.0.1:{args.port}/api-im/platform/ws and http://127.0.0.1:{args.port}/api-im/files/upload", flush=True)

    try:
        while True:
            client, _ = srv.accept()
            threading.Thread(target=handle_connection, args=(client, state), daemon=True).start()
    except KeyboardInterrupt:
        pass
    finally:
        srv.close()


if __name__ == "__main__":
    main()
