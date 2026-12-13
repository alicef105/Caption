"""Transcription worker for cloud providers and a local HTTP service."""
import base64
import contextlib
from concurrent.futures import ThreadPoolExecutor, wait, FIRST_COMPLETED
from datetime import datetime, timedelta, timezone
import hashlib
import hmac
import json
import math
import os
from pathlib import Path
import re
import subprocess
import sys
from threading import Event, Lock
import time
import urllib.parse
import uuid
import wave

PROTOCOL = sys.stdout


def emit(kind, **data):
    print(json.dumps({"type": kind, **data}, ensure_ascii=False), file=PROTOCOL, flush=True)


def atomic_json(path, value):
    temporary = Path(str(path) + ".tmp")
    temporary.write_text(json.dumps(value, ensure_ascii=False, indent=2), encoding="utf-8")
    temporary.replace(path)


def checked(response):
    if response.status_code >= 400:
        raise RuntimeError(f"云端 HTTP {response.status_code}，请检查服务权限、网络或稍后重试")
    data = response.json()
    if data.get("error_code") or data.get("err_no") or data.get("error"):
        raise RuntimeError(str(data.get("error_msg") or data.get("err_msg") or data.get("error_description") or data.get("error", "未知云端错误")))
    return data


def require(config, *keys):
    missing = [key for key in keys if not config.get(key, "").strip()]
    if missing:
        raise RuntimeError("请先在“设置 → 语音识别配置”填写：" + ", ".join(missing))


def ffmpeg(config, *args):
    path = config.get("FfmpegPath")
    if not path:
        import imageio_ffmpeg
        path = imageio_ffmpeg.get_ffmpeg_exe()
    result = subprocess.run([path, "-hide_banner", "-loglevel", "error", "-nostdin", "-y", *map(str, args)],
                            stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                            creationflags=0x08000000 if os.name == "nt" else 0)
    if result.returncode:
        raise RuntimeError("音频处理失败：" + result.stderr.decode("utf-8", "replace")[-1200:])


def duration(path):
    with wave.open(str(path), "rb") as reader:
        return reader.getnframes() / reader.getframerate()


def chunk_ranges(path, maximum):
    """Use shared sample boundaries, preferring sustained pauses before the limit."""
    import array
    with wave.open(str(path), "rb") as reader:
        rate, total = reader.getframerate(), reader.getnframes()
        limit = int(maximum * rate)
        width = max(1, rate // 20)
        start = 0
        while start < total:
            end = min(start + limit, total)
            if end < total:
                end = min(end, total - min(5 * rate, limit // 4))
                left = max(start + limit // 2, end - 8 * rate)
                reader.setpos(left)
                samples = array.array("h", reader.readframes(end - left))
                if sys.byteorder != "little":
                    samples.byteswap()
                energies = [sum(map(abs, samples[i:i + width])) / width
                            for i in range(0, len(samples) - width + 1, width)]
                if energies:
                    floor = sorted(energies)[len(energies) // 8]
                    threshold = max(80, min(450, floor * 1.6))
                    pauses = []
                    first = 0
                    for i, energy in enumerate(energies + [float("inf")]):
                        if energy > threshold:
                            if i - first >= 6:
                                pauses.append((first + i) * width // 2)
                            first = i + 1
                    cut = pauses[-1] if pauses else energies.index(min(energies)) * width + width // 2
                    end = left + cut
            yield start / rate, end / rate
            start = end


def wav_slice(source, destination, start, end):
    with wave.open(str(source), "rb") as reader:
        with wave.open(str(destination), "wb") as writer:
            writer.setparams(reader.getparams())
            reader.setpos(round(start * reader.getframerate()))
            writer.writeframes(reader.readframes(round(end * reader.getframerate()) - reader.tell()))


def segment(start, end, text):
    return {"start": float(start), "end": float(end), "text": str(text).strip()}


def tencent(path, config, state, save):
    import requests
    require(config, "TencentAppId", "TencentSecretId", "TencentSecretKey")
    params = {"engine_type": "16k_zh", "secretid": config["TencentSecretId"],
              "timestamp": str(int(time.time())), "voice_format": "wav", "word_info": "3",
              "sentence_max_length": "30", "first_channel_only": "1", "filter_punc": "0"}
    query = "&".join(f"{key}={params[key]}" for key in sorted(params))
    route = f"asr.cloud.tencent.com/asr/flash/v1/{config['TencentAppId']}?{query}"
    signature = base64.b64encode(hmac.new(config["TencentSecretKey"].encode(), ("POST" + route).encode(), hashlib.sha1).digest()).decode()
    with path.open("rb") as audio:
        data = checked(requests.post("https://" + route, headers={"Authorization": signature,
                       "Content-Type": "application/octet-stream"}, data=audio, timeout=(30, 1800)))
    if data.get("code") != 0:
        raise RuntimeError(f"腾讯云 {data.get('code')}：{data.get('message')}")
    return [segment(item["start_time"] / 1000, item["end_time"] / 1000, item["text"])
            for channel in data.get("flash_result", []) for item in channel.get("sentence_list", [])]


def tencent_standard(path, config, state, update, prepare, cancelled):
    try:
        from tencentcloud.common import credential
        from tencentcloud.common.exception.tencent_cloud_sdk_exception import TencentCloudSDKException
        from tencentcloud.common.profile.client_profile import ClientProfile
        from tencentcloud.common.profile.http_profile import HttpProfile
        from tencentcloud.asr.v20190614 import asr_client, models
    except ImportError as error:
        raise RuntimeError("请在应用使用的 Python 环境安装 tencentcloud-sdk-python-asr。") from error

    http = HttpProfile(endpoint="asr.tencentcloudapi.com", reqTimeout=30)
    client = asr_client.AsrClient(credential.Credential(config["TencentSecretId"], config["TencentSecretKey"]),
                                  "", ClientProfile(httpProfile=http))

    def call(action, request):
        try:
            return action(request)
        except TencentCloudSDKException as error:
            code = error.get_code() or "网络异常"
            if code in ("FailedOperation.UserHasNoFreeAmount", "FailedOperation.UserHasNoAmount",
                        "FailedOperation.ServiceIsolate"):
                raise RuntimeError("腾讯云录音文件识别普通版额度不足或服务已停用，请检查腾讯云账户。") from error
            if code == "FailedOperation.NoSuchTask":
                raise
            raise RuntimeError(f"腾讯云普通版请求失败（{code}），可重试已保存的任务。") from error

    if state.get("status") == "processing":
        # Tencent can reuse a task ID after its 24-hour validity window.
        submitted = datetime.fromisoformat(state["submittedAt"].replace("Z", "+00:00"))
        if datetime.now(timezone.utc) - submitted >= timedelta(hours=24):
            update(status="expired")

    if state.get("status") != "processing":
        prepare()
        size = path.stat().st_size
        if size > 5_000_000:
            raise RuntimeError("腾讯云普通版音频分片超过 5 MB。")
        request = models.CreateRecTaskRequest()
        request.EngineModelType = "16k_zh"
        request.ChannelNum = 1
        request.ResTextFormat = 3
        request.SourceType = 1
        request.VoiceFormat = "wav"
        request.DataLen = size
        request.Data = base64.b64encode(path.read_bytes()).decode("ascii")
        if cancelled.is_set():
            return None
        task_id = call(client.CreateRecTask, request).Data.TaskId
        update(taskId=task_id, submittedAt=datetime.now(timezone.utc).isoformat(timespec="seconds").replace("+00:00", "Z"),
               status="processing", segments=[])

    query = models.DescribeTaskStatusRequest()
    query.TaskId = state["taskId"]
    deadline = time.monotonic() + 3 * 3600
    while not cancelled.is_set() and time.monotonic() < deadline:
        try:
            result = call(client.DescribeTaskStatus, query).Data
        except TencentCloudSDKException as error:
            if cancelled.wait(5):
                return None
            try:
                result = call(client.DescribeTaskStatus, query).Data
            except TencentCloudSDKException:
                raise RuntimeError("腾讯云暂未找到已提交的普通版任务，可稍后重试。") from error
        if result.Status == 2:
            details = result.ResultDetail or []
            if not details and (result.Result or "").strip():
                raise RuntimeError("腾讯云普通版返回了文本，但缺少字幕时间戳。")
            return [segment(item.StartMs / 1000, item.EndMs / 1000, item.FinalSentence)
                    for item in details if item.FinalSentence]
        if result.Status == 3:
            update(status="failed")
            if any(word in (result.ErrorMsg or "").lower()
                   for word in ("quota", "no free amount", "insufficient balance", "额度", "欠费")):
                raise RuntimeError("腾讯云录音文件识别普通版额度不足，请检查腾讯云账户。")
            raise RuntimeError(f"腾讯云普通版识别失败：{result.ErrorMsg or '可重试此分片'}")
        if result.Status not in (0, 1):
            raise RuntimeError(f"腾讯云普通版返回未知任务状态：{result.Status}")
        cancelled.wait(5)
    if cancelled.is_set():
        return None
    raise RuntimeError("腾讯云普通版等待超时，重试将继续查询已提交任务。")


def merge_chunk(state):
    start, end = state["start"], state["end"]
    for item in state["segments"]:
        begin = max(start, min(end, start + item["start"]))
        finish = max(begin, min(end, start + item["end"]))
        if item["text"] and finish > begin:
            yield segment(begin, finish, item["text"])


def run_tencent_standard(normalized, work, output, config, states, save):
    lock = Lock()
    cancelled = Event()
    indices = [index for index, state in enumerate(states) if state.get("status") != "completed"]
    indices.sort(key=lambda index: states[index].get("status") != "processing")
    done = len(states) - len(indices)

    def recognize(index):
        state = states[index]
        chunk = work / f"chunk-{index:04}.wav"

        def update(**fields):
            with lock:
                state.update(fields)
                save()

        try:
            segments = tencent_standard(chunk, config, state, update,
                                        lambda: wav_slice(normalized, chunk, state["start"], state["end"]), cancelled)
            if segments is not None:
                update(status="completed", segments=segments)
        finally:
            chunk.unlink(missing_ok=True)

    def partial():
        with lock:
            segments = [item for state in states if state.get("status") == "completed" for item in merge_chunk(state)]
        atomic_json(output / "partial.json", {"segments": segments, "complete": False})

    completed_seconds = sum(s["end"] - s["start"] for s in states if s.get("status") == "completed")
    total_seconds = sum(s["end"] - s["start"] for s in states)
    def report():
        emit("progress", progress=min(99, completed_seconds / max(0.001, total_seconds) * 100),
             message=f"腾讯云普通版转写中，已完成 {done}/{len(states)} 片")
    report()
    with ThreadPoolExecutor(max_workers=3) as pool:
        remaining = iter(indices)
        pending = {}
        def fill():
            while len(pending) < 3:
                i = next(remaining, None)
                if i is None:
                    break
                pending[pool.submit(recognize, i)] = i
        fill()
        try:
            while pending:
                finished, _ = wait(pending, return_when=FIRST_COMPLETED)
                for future in finished:
                    index = pending.pop(future)
                    future.result()
                    done += 1
                    completed_seconds += states[index]["end"] - states[index]["start"]
                    partial()
                    report()
                fill()
        except Exception:
            cancelled.set()
            raise
    return [item for state in states for item in merge_chunk(state)]


def baidu_token(config):
    import requests
    require(config, "BaiduApiKey", "BaiduSecretKey")
    result = checked(requests.post("https://aip.baidubce.com/oauth/2.0/token", data={
        "grant_type": "client_credentials", "client_id": config["BaiduApiKey"], "client_secret": config["BaiduSecretKey"]}, timeout=30))
    return result["access_token"]


def baidu_short(path, config, state, save):
    import requests
    # Read using wave instead of assuming a WAV header size.
    with wave.open(str(path), "rb") as reader:
        pcm = reader.readframes(reader.getnframes())
    result = checked(requests.post("https://vop.baidu.com/server_api", json={
        "format": "pcm", "rate": 16000, "channel": 1, "cuid": "ilearn-audio-desktop",
        "token": baidu_token(config), "dev_pid": 1537, "len": len(pcm),
        "speech": base64.b64encode(pcm).decode()}, timeout=(30, 180)))
    return [segment(0, duration(path), "".join(result.get("result", [])))]


def baidu_file(path, config, state, save):
    import requests
    require(config, "BaiduApiKey", "BaiduSecretKey", "BosAccessKey", "BosSecretKey", "BosEndpoint", "BosBucket")
    from baidubce.auth.bce_credentials import BceCredentials
    from baidubce.bce_client_configuration import BceClientConfiguration
    from baidubce.services.bos.bos_client import BosClient
    client = BosClient(BceClientConfiguration(credentials=BceCredentials(config["BosAccessKey"], config["BosSecretKey"]), endpoint=config["BosEndpoint"]))
    token = baidu_token(config)
    if not state.get("task_id"):
        key = state.setdefault("object_key", "ilearn-asr/" + uuid.uuid4().hex + ".wav")
        save()
        emit("stage", message="正在上传百度 BOS")
        client.put_object_from_file(config["BosBucket"], key, str(path))
        url = client.generate_pre_signed_url(config["BosBucket"], key, expiration_in_seconds=86400, protocol="https")
        if isinstance(url, bytes):
            url = url.decode()
        data = checked(requests.post("https://aip.baidubce.com/rpc/2.0/aasr/v1/create", params={"access_token": token},
                                    json={"speech_url": url, "format": "wav", "rate": 16000, "pid": 80006}, timeout=60))
        state["task_id"] = data["task_id"]
        save()
    deadline = time.monotonic() + 13 * 3600
    while time.monotonic() < deadline:
        emit("stage", message=f"百度转写中，任务 {state['task_id']}")
        data = checked(requests.post("https://aip.baidubce.com/rpc/2.0/aasr/v1/query", params={"access_token": token},
                                    json={"task_ids": [state["task_id"]]}, timeout=60))
        tasks = data.get("tasks_info", [])
        if not tasks:
            raise RuntimeError("百度未返回任务信息，请检查任务是否过期或权限是否正确")
        task = tasks[0]
        if task["task_status"] == "Failure":
            state.pop("task_id", None)
            save()
            raise RuntimeError("百度转写失败：" + str(task.get("task_result", {})))
        if task["task_status"] == "Success":
            result = task["task_result"]
            segments = [segment(float(item["begin_time"]) / 1000, float(item["end_time"]) / 1000,
                                "".join(item["res"]) if isinstance(item["res"], list) else item["res"])
                        for item in result.get("detailed_result", [])]
            if not segments and result.get("result"):
                raise RuntimeError("百度未返回字幕时间戳，请确认使用 pid=80006 字幕模型")
            try:
                client.delete_object(config["BosBucket"], state["object_key"])
            except Exception:
                emit("stage", message="转写成功；BOS 临时文件未删除，可按对象键手动清理：" + state["object_key"])
            return segments
        time.sleep(10)
    raise RuntimeError("百度等待超时，重试将继续查询已提交任务")


def xunfei(path, config, state, save):
    import requests
    require(config, "XunfeiAppId", "XunfeiSecretKey")

    def signed():
        timestamp = str(int(time.time()))
        digest = hashlib.md5((config["XunfeiAppId"] + timestamp).encode()).hexdigest()
        signature = base64.b64encode(hmac.new(config["XunfeiSecretKey"].encode(), digest.encode(), hashlib.sha1).digest()).decode()
        return {"appId": config["XunfeiAppId"], "ts": timestamp, "signa": signature}

    def valid(data):
        if str(data.get("code")) != "000000":
            raise RuntimeError(f"讯飞 {data.get('code')}：{data.get('descInfo')}")
        return data["content"]

    if not state.get("order_id"):
        params = {**signed(), "fileName": path.name, "fileSize": path.stat().st_size,
                  "duration": math.ceil(duration(path)), "language": "cn"}
        with path.open("rb") as audio:
            content = valid(checked(requests.post("https://raasr.xfyun.cn/v2/api/upload", params=params,
                headers={"Content-Type": "application/octet-stream"}, data=audio, timeout=(30, 600))))
        state["order_id"] = content["orderId"]
        save()
    deadline = time.monotonic() + 6 * 3600
    while time.monotonic() < deadline:
        emit("stage", message=f"讯飞转写中，订单 {state['order_id']}")
        content = valid(checked(requests.post("https://raasr.xfyun.cn/v2/api/getResult",
            params={**signed(), "orderId": state["order_id"], "resultType": "transfer"},
            files={"placeholder": (None, "")}, timeout=60)))
        info = content["orderInfo"]
        if int(info.get("failType", 0)) != 0 or int(info.get("status", 0)) == -1:
            state.pop("order_id", None)
            save()
            raise RuntimeError("讯飞转写失败：" + str(info))
        if int(info["status"]) == 4:
            result = content["orderResult"]
            if isinstance(result, str):
                result = json.loads(result)
            segments = []
            for item in result.get("lattice", result.get("lattice2", [])):
                best = item["json_1best"]
                if isinstance(best, str):
                    best = json.loads(best)
                st = best["st"]
                text = "".join(word["cw"][0]["w"] for part in st["rt"] for word in part["ws"] if word.get("cw"))
                segments.append(segment(float(st["bg"]) / 1000, float(st["ed"]) / 1000, text))
            return segments
        time.sleep(10)
    raise RuntimeError("讯飞等待超时，重试将继续查询已提交订单")


def local_options(config):
    endpoint = (config.get("LocalEndpoint") or "").strip()
    try:
        url = urllib.parse.urlsplit(endpoint)
        valid = (url.scheme in ("http", "https") and url.hostname in ("localhost", "127.0.0.1", "::1")
                 and url.port != 0 and url.username is None and not url.query and not url.fragment
                 and url.path not in ("", "/") and "\\" not in endpoint)
    except ValueError:
        valid = False
    if not valid:
        raise RuntimeError("请在“本地识别”填写完整的本机接口地址，例如 http://127.0.0.1:8000/v1/audio/transcriptions。")
    model = (config.get("LocalModel") or "").strip()
    if not model:
        raise RuntimeError("请在“本地识别”填写本机服务提供的模型名称。")
    return endpoint, model, (config.get("LocalLanguage") or "").strip()


def local_transcription(path, config, state, save):
    import requests
    endpoint, model, language = local_options(config)
    fields = {"model": model, "response_format": "verbose_json", "timestamp_granularities[]": "segment"}
    if language:
        fields["language"] = language
    token = (config.get("LocalApiKey") or "").strip()
    headers = {"Authorization": "Bearer " + token} if token else {}
    try:
        with requests.Session() as session, path.open("rb") as audio:
            # Keep audio and optional credentials on loopback, including on machines with a proxy.
            session.trust_env = False
            response = session.post(endpoint, files={"file": (path.name, audio, "audio/wav")},
                                    data=fields, headers=headers, allow_redirects=False, timeout=(5, 1800))
    except requests.Timeout as error:
        raise RuntimeError("本地识别超时，请检查本机服务状态后重试。") from error
    except requests.RequestException as error:
        raise RuntimeError("无法连接本地识别服务，请检查服务是否已启动、地址和端口是否正确。") from error
    if not 200 <= response.status_code < 300:
        hint = {401: "请检查本地服务的 API Key", 403: "请检查本地服务的 API Key",
                404: "请检查完整接口路径和模型名称", 422: "请检查模型名称及 verbose_json 支持情况"}
        raise RuntimeError(f"本地识别 HTTP {response.status_code}，{hint.get(response.status_code, '请检查本地服务配置')}。")
    try:
        data = response.json()
    except ValueError as error:
        raise RuntimeError("本机接口未返回 JSON，请检查转写接口路径。") from error
    if not isinstance(data, dict) or data.get("error"):
        raise RuntimeError("本地服务未返回有效的转写结果，请检查模型和接口配置。")

    entries = data.get("segments")
    if not entries and isinstance(data.get("text"), str):
        text = data["text"].strip()
        if not text:
            return []
        state["chunk_timing"] = True
        return [segment(0, duration(path), text)]
    if not isinstance(entries, list):
        raise RuntimeError("本地识别结果缺少 segments 或 text 字段。")
    segments = []
    length = duration(path)
    for item in entries:
        if not isinstance(item, dict) or not isinstance(item.get("text"), str):
            raise RuntimeError("本地识别返回的字幕格式错误，请检查 segments 中的 text 字段。")
        if not item["text"].strip():
            continue
        try:
            start, end = float(item["start"]), float(item["end"])
            if not (math.isfinite(start) and math.isfinite(end) and 0 <= start < end and start < length):
                raise ValueError
        except (KeyError, ValueError, TypeError, OverflowError) as error:
            raise RuntimeError("本地字幕时间戳无效，start 和 end 应为相对当前音频分片的秒数。") from error
        segments.append(segment(start, end, item["text"]))
    return segments


PROVIDERS = {"tencent": tencent, "baidu": baidu_file, "baidu-short": baidu_short, "xunfei": xunfei,
             "local": local_transcription}


def srt_time(seconds):
    milliseconds = max(0, round(seconds * 1000))
    hours, milliseconds = divmod(milliseconds, 3600000)
    minutes, milliseconds = divmod(milliseconds, 60000)
    seconds, milliseconds = divmod(milliseconds, 1000)
    return f"{hours:02}:{minutes:02}:{seconds:02},{milliseconds:03}"


def run_job(job):
    source = Path(job["source"])
    output = Path(job["output"])
    output.mkdir(parents=True, exist_ok=True)
    provider = job["provider"]
    config = job["settings"]
    requirements = {
        "tencent": ("TencentAppId", "TencentSecretId", "TencentSecretKey"),
        "tencent-standard": ("TencentSecretId", "TencentSecretKey"),
        "baidu": ("BaiduApiKey", "BaiduSecretKey", "BosAccessKey", "BosSecretKey", "BosEndpoint", "BosBucket"),
        "baidu-short": ("BaiduApiKey", "BaiduSecretKey"),
        "xunfei": ("XunfeiAppId", "XunfeiSecretKey"),
        "local": (),
    }
    if provider not in requirements:
        raise RuntimeError("未知识别平台")
    require(config, *requirements[provider])
    stat = source.stat()
    start_ms = int(job.get("startMs") or 0)
    end_ms = job.get("endMs")
    if start_ms < 0 or (end_ms is not None and end_ms <= start_ms):
        raise ValueError("选区时间无效")
    if provider == "local":
        recognition_key = local_options(config)
    else:
        account = {"tencent": "TencentAppId", "tencent-standard": "TencentSecretId",
                   "baidu": "BaiduApiKey", "baidu-short": "BaiduApiKey", "xunfei": "XunfeiAppId"}[provider]
        recognition_key = config.get(account)
    identity = [str(source.resolve()), stat.st_size, stat.st_mtime_ns, provider]
    def key(values):
        return hashlib.sha256(json.dumps(values, ensure_ascii=False).encode()).hexdigest()[:20]
    fingerprint = key(identity + [start_ms, end_ms, recognition_key, "pauses-v2"])
    if provider != "local" and start_ms == 0 and end_ms is None:
        legacy = key(identity + ["paraformer-zh", "", config.get("TencentSecretId" if provider == "tencent-standard" else "TencentAppId"),
                                config.get("BaiduApiKey"), config.get("XunfeiAppId"), "pipeline-v1"])
        if (output / (".asr-" + legacy) / "manifest.json").exists():
            fingerprint = legacy
    work = output / (".asr-" + fingerprint)
    work.mkdir(exist_ok=True)
    manifest_path = work / "manifest.json"
    manifest = json.loads(manifest_path.read_text(encoding="utf-8")) if manifest_path.exists() else {"source": str(source), "provider": provider, "chunks": {}}

    def save():
        atomic_json(manifest_path, manifest)

    normalized = work / "normalized.wav"
    if not normalized.exists():
        emit("progress", progress=0, message="正在转换为 16kHz 单声道音频")
        temporary = work / "normalizing.wav"
        args = ["-ss", start_ms / 1000, "-i", source]
        if end_ms is not None:
            args.extend(["-t", (end_ms - start_ms) / 1000])
        ffmpeg(config, *args, "-map", "0:a:0", "-vn", "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le", temporary)
        temporary.replace(normalized)
    total = duration(normalized)
    maximum = {"tencent": 1200, "tencent-standard": 120, "baidu": 1800, "baidu-short": 50,
               "xunfei": 1800, "local": 120}[provider]
    if total <= 0:
        raise ValueError("选区内没有有效音频")
    if "ranges" not in manifest:
        existing = manifest["chunks"]
        ranges = []
        index = 0
        while str(index) in existing:
            state = existing[str(index)]
            ranges.append([state["start"], state["end"]])
            index += 1
        offset = ranges[-1][1] if ranges else 0
        ranges.extend([max(start, offset), end] for start, end in chunk_ranges(normalized, maximum) if end > offset)
        manifest["ranges"] = ranges
        save()
    ranges = manifest["ranges"]
    all_segments = []
    if provider == "tencent-standard":
        states = [manifest["chunks"].setdefault(str(index), {"start": start, "end": end})
                  for index, (start, end) in enumerate(ranges)]
        all_segments = run_tencent_standard(normalized, work, output, config, states, save)
        ranges = []
    for index, (start, end) in enumerate(ranges):
        state = manifest["chunks"].setdefault(str(index), {"start": start, "end": end})
        emit("progress", progress=start / total * 100, message=f"片段 {index + 1}/{len(ranges)}，{srt_time(start)}–{srt_time(end)}")
        if "segments" not in state:
            chunk = work / f"chunk-{index:04}.wav"
            wav_slice(normalized, chunk, start, end)
            try:
                state["segments"] = PROVIDERS[provider](chunk, config, state, save)
                save()
            finally:
                chunk.unlink(missing_ok=True)
        all_segments.extend(merge_chunk(state))
        # Keep a durable partial transcript after every successful chunk.
        atomic_json(output / "partial.json", {"segments": all_segments, "complete": False})
    all_segments.sort(key=lambda item: (item["start"], item["end"]))
    text = "\n".join(item["text"] for item in all_segments)
    srt = "\n\n".join(f"{i + 1}\n{srt_time(item['start'])} --> {srt_time(item['end'])}\n{item['text']}" for i, item in enumerate(all_segments))
    metadata_path = Path(str(source) + ".audio.json")
    metadata = job.get("metadata")
    if metadata is None and metadata_path.exists():
        metadata = json.loads(metadata_path.read_text(encoding="utf-8-sig"))
    chunk_timing = provider == "baidu-short" or any(s.get("chunk_timing") for s in manifest["chunks"].values())
    result = {"source": str(source), "provider": provider, "duration": total, "segments": all_segments,
              "source_metadata": metadata, "timestamp_kind": "chunk" if chunk_timing else "recognizer"}
    (output / "transcript.txt").write_text(text, encoding="utf-8-sig")
    (output / "transcript.srt").write_text(srt + "\n", encoding="utf-8-sig")
    atomic_json(output / "transcript.json", result)
    if metadata and float(metadata.get("Start", 0)) > 0:
        offset = float(metadata["Start"])
        (output / "transcript-original-time.srt").write_text("\n\n".join(
            f"{i + 1}\n{srt_time(item['start'] + offset)} --> {srt_time(item['end'] + offset)}\n{item['text']}"
            for i, item in enumerate(all_segments)) + "\n", encoding="utf-8-sig")
    else:
        (output / "transcript-original-time.srt").unlink(missing_ok=True)
    normalized.unlink(missing_ok=True)
    (output / "partial.json").unlink(missing_ok=True)
    message = "识别完成"
    if provider == "local" and chunk_timing:
        message += "，未返回时间戳的文字按音频分片定位。"
    emit("completed", progress=100, message=message, output=str(output), text=text)


def main():
    for line in sys.stdin:
        try:
            job = json.loads(line)
            with contextlib.redirect_stdout(sys.stderr):
                try:
                    run_job(job)
                finally:
                    for wav in Path(job["output"]).glob(".asr-*/*.wav"):
                        if wav.name in ("normalized.wav", "normalizing.wav") or wav.name.startswith("chunk-"):
                            wav.unlink(missing_ok=True)
        except Exception as error:
            # Do not include HTTP request URLs or credentials in UI errors.
            message = str(error)
            if error.__class__.__module__.startswith(("requests", "urllib3", "baidubce")):
                message = f"网络或云端请求失败（{type(error).__name__}），可重试已保存的任务。"
            emit("error", message=message[:1800])


if __name__ == "__main__":
    main()
