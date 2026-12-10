"""ctypes binding for Discord's libdave C API (dave/dave.h).

libdave version: 1.3.0 (prebuilt Windows x64)
DLL:  D:\\Users\\Administrator\\AppData\\Local\\Temp\\opencode\\libdave-win\\bin\\libdave.dll
HDR:  D:\\Users\\Administrator\\AppData\\Local\\Temp\\opencode\\libdave-win\\include\\dave\\dave.h

The DLL is a static build over mlspp + BoringSSL, so no other native dependency is
needed. Only the functions used by the voice harness are bound here; the whole
surface is declared in dave.h if more is needed later.
"""
import ctypes
from ctypes import (CFUNCTYPE, POINTER, byref, c_bool, c_char_p, c_int, c_size_t,
                    c_uint8, c_uint16, c_uint32, c_uint64, c_void_p, cast,
                    create_string_buffer)

DLL_PATH = r"D:\Users\Administrator\AppData\Local\Temp\opencode\libdave-win\bin\libdave.dll"

# DAVECodec
CODEC_UNKNOWN, CODEC_OPUS, CODEC_VP8, CODEC_VP9, CODEC_H264, CODEC_H265, CODEC_AV1 = range(7)
# DAVEMediaType
MEDIA_AUDIO, MEDIA_VIDEO = 0, 1
# DAVEEncryptorResultCode / DAVEDecryptorResultCode success value
RESULT_SUCCESS = 0

# DAVEMLSFailureCallback(source, reason, userData)
MLSFailureCallback = CFUNCTYPE(None, c_char_p, c_char_p, c_void_p)
BytePtr = POINTER(c_uint8)
U64Ptr = POINTER(c_uint64)
SizePtr = POINTER(c_size_t)


class DaveCommitResult:
    """Owns a DAVECommitResultHandle and exposes the roster the commit produced."""

    def __init__(self, dave, handle):
        self._dave = dave
        self._handle = handle

    @property
    def is_failed(self):
        return bool(self._dave.lib.daveCommitResultIsFailed(self._handle))

    @property
    def is_ignored(self):
        return bool(self._dave.lib.daveCommitResultIsIgnored(self._handle))

    @property
    def roster(self):
        ids, length = U64Ptr(), c_size_t()
        self._dave.lib.daveCommitResultGetRosterMemberIds(self._handle, byref(ids), byref(length))
        try:
            return {int(ids[i]) for i in range(length.value)} if ids else set()
        finally:
            if ids:
                self._dave.lib.daveFree(ids)

    def signature(self, roster_id):
        data, length = BytePtr(), c_size_t()
        self._dave.lib.daveCommitResultGetRosterMemberSignature(self._handle, c_uint64(roster_id), byref(data), byref(length))
        try:
            return bytes(ctypes.string_at(data, length.value)) if data else b""
        finally:
            if data:
                self._dave.lib.daveFree(data)

    def __del__(self):
        if getattr(self, "_handle", None):
            self._dave.lib.daveCommitResultDestroy(self._handle)
            self._handle = None


class DaveWelcomeResult:
    """Owns a DAVEWelcomeResultHandle (null when the welcome was rejected)."""

    def __init__(self, dave, handle):
        self._dave = dave
        self._handle = handle

    @property
    def accepted(self):
        return bool(self._handle)

    @property
    def roster(self):
        if not self._handle:
            return set()
        ids, length = U64Ptr(), c_size_t()
        self._dave.lib.daveWelcomeResultGetRosterMemberIds(self._handle, byref(ids), byref(length))
        try:
            return {int(ids[i]) for i in range(length.value)} if ids else set()
        finally:
            if ids:
                self._dave.lib.daveFree(ids)

    def __del__(self):
        if getattr(self, "_handle", None):
            self._dave.lib.daveWelcomeResultDestroy(self._handle)
            self._handle = None


class LibDave:
    """A loaded libdave.dll with argtypes/restypes bound."""

    def __init__(self, path=DLL_PATH):
        lib = ctypes.CDLL(path)
        self.lib = lib

        def bind(name, restype, *argtypes):
            fn = getattr(lib, name)
            fn.restype = restype
            fn.argtypes = list(argtypes)
            return fn

        self._max_protocol = bind("daveMaxSupportedProtocolVersion", c_uint16)
        bind("daveFree", None, c_void_p)
        bind("daveSessionCreate", c_void_p, c_void_p, c_char_p, MLSFailureCallback, c_void_p)
        bind("daveSessionDestroy", None, c_void_p)
        bind("daveSessionInit", None, c_void_p, c_uint16, c_uint64, c_char_p)
        bind("daveSessionReset", None, c_void_p)
        bind("daveSessionSetProtocolVersion", None, c_void_p, c_uint16)
        bind("daveSessionGetProtocolVersion", c_uint16, c_void_p)
        bind("daveSessionGetLastEpochAuthenticator", None, c_void_p, POINTER(BytePtr), SizePtr)
        bind("daveSessionSetExternalSender", None, c_void_p, BytePtr, c_size_t)
        bind("daveSessionAddRecognizedUser", None, c_void_p, c_char_p)
        bind("daveSessionRemoveRecognizedUser", None, c_void_p, c_char_p)
        bind("daveSessionProcessProposals", None, c_void_p, BytePtr, c_size_t, POINTER(BytePtr), SizePtr)
        bind("daveSessionProcessCommit", c_void_p, c_void_p, BytePtr, c_size_t)
        bind("daveSessionProcessWelcome", c_void_p, c_void_p, BytePtr, c_size_t)
        bind("daveSessionGetMarshalledKeyPackage", None, c_void_p, POINTER(BytePtr), SizePtr)
        bind("daveSessionGetKeyRatchet", c_void_p, c_void_p, c_char_p)
        bind("daveKeyRatchetDestroy", None, c_void_p)
        bind("daveCommitResultIsFailed", c_bool, c_void_p)
        bind("daveCommitResultIsIgnored", c_bool, c_void_p)
        bind("daveCommitResultGetRosterMemberIds", None, c_void_p, POINTER(U64Ptr), SizePtr)
        bind("daveCommitResultGetRosterMemberSignature", None, c_void_p, c_uint64, POINTER(BytePtr), SizePtr)
        bind("daveCommitResultDestroy", None, c_void_p)
        bind("daveWelcomeResultGetRosterMemberIds", None, c_void_p, POINTER(U64Ptr), SizePtr)
        bind("daveWelcomeResultGetRosterMemberSignature", None, c_void_p, c_uint64, POINTER(BytePtr), SizePtr)
        bind("daveWelcomeResultDestroy", None, c_void_p)
        bind("daveEncryptorCreate", c_void_p)
        bind("daveEncryptorDestroy", None, c_void_p)
        bind("daveEncryptorSetKeyRatchet", None, c_void_p, c_void_p)
        bind("daveEncryptorSetPassthroughMode", None, c_void_p, c_bool)
        bind("daveEncryptorAssignSsrcToCodec", None, c_void_p, c_uint32, c_int)
        bind("daveEncryptorGetProtocolVersion", c_uint16, c_void_p)
        bind("daveEncryptorGetMaxCiphertextByteSize", c_size_t, c_void_p, c_int, c_size_t)
        bind("daveEncryptorHasKeyRatchet", c_bool, c_void_p)
        bind("daveEncryptorIsPassthroughMode", c_bool, c_void_p)
        bind("daveEncryptorEncrypt", c_int, c_void_p, c_int, c_uint32, BytePtr, c_size_t,
             BytePtr, c_size_t, SizePtr)
        bind("daveDecryptorCreate", c_void_p)
        bind("daveDecryptorDestroy", None, c_void_p)
        bind("daveDecryptorTransitionToKeyRatchet", None, c_void_p, c_void_p)
        bind("daveDecryptorTransitionToPassthroughMode", None, c_void_p, c_bool)
        bind("daveDecryptorDecrypt", c_int, c_void_p, c_int, BytePtr, c_size_t, BytePtr, c_size_t, SizePtr)
        bind("daveDecryptorGetMaxPlaintextByteSize", c_size_t, c_void_p, c_int, c_size_t)
        self._failure_callback = None

    @property
    def max_protocol_version(self):
        return int(self._max_protocol())

    def free(self, pointer):
        if pointer:
            self.lib.daveFree(cast(pointer, c_void_p))

    def session(self, auth_session_id=b"", on_failure=None):
        return DaveSession(self, auth_session_id, on_failure)


def _buffer(data):
    """A ctypes buffer for bytes; never null so a zero length is safe."""
    if not data:
        return create_string_buffer(b"\x00", 1), 0
    buf = create_string_buffer(data, len(data))
    return buf, len(data)


class DaveSession:
    """One DAVE MLS session (client). Mirrors DaveSessionManager.ts."""

    def __init__(self, dave, auth_session_id=b"", on_failure=None):
        self.dave = dave
        self.failures = []
        self._callback = None

        def _on_failure(source, reason, _user):
            failure = (source.decode() if source else "", reason.decode() if reason else "")
            self.failures.append(failure)
            if on_failure:
                on_failure(*failure)

        self._callback = MLSFailureCallback(_on_failure)
        self.handle = dave.lib.daveSessionCreate(None, auth_session_id or None, self._callback, None)
        if not self.handle:
            raise RuntimeError("daveSessionCreate returned NULL")

    def init(self, version, group_id, self_user_id):
        self.dave.lib.daveSessionInit(self.handle, version, group_id, str(self_user_id).encode())

    def reset(self):
        self.dave.lib.daveSessionReset(self.handle)

    def set_external_sender(self, package):
        buf, length = _buffer(package)
        self.dave.lib.daveSessionSetExternalSender(self.handle, cast(buf, BytePtr), length)

    def add_recognized_user(self, user_id):
        self.dave.lib.daveSessionAddRecognizedUser(self.handle, str(user_id).encode())

    def remove_recognized_user(self, user_id):
        self.dave.lib.daveSessionRemoveRecognizedUser(self.handle, str(user_id).encode())

    def key_package(self):
        data, length = BytePtr(), c_size_t()
        self.dave.lib.daveSessionGetMarshalledKeyPackage(self.handle, byref(data), byref(length))
        try:
            return bytes(ctypes.string_at(data, length.value)) if data else b""
        finally:
            if data:
                self.dave.free(data)

    def process_proposals(self, proposals):
        """Returns commit||welcome bytes, or None when there is nothing to commit."""
        data, length = BytePtr(), c_size_t()
        buf, size = _buffer(proposals)
        self.dave.lib.daveSessionProcessProposals(self.handle, cast(buf, BytePtr), size, byref(data), byref(length))
        try:
            return bytes(ctypes.string_at(data, length.value)) if data else None
        finally:
            if data:
                self.dave.free(data)

    def process_commit(self, commit):
        buf, size = _buffer(commit)
        return DaveCommitResult(self.dave, self.dave.lib.daveSessionProcessCommit(self.handle, cast(buf, BytePtr), size))

    def process_welcome(self, welcome):
        buf, size = _buffer(welcome)
        return DaveWelcomeResult(self.dave, self.dave.lib.daveSessionProcessWelcome(self.handle, cast(buf, BytePtr), size))

    def key_ratchet(self, user_id):
        handle = self.dave.lib.daveSessionGetKeyRatchet(self.handle, str(user_id).encode())
        return KeyRatchet(self.dave, handle) if handle else None

    def last_epoch_authenticator(self):
        data, length = BytePtr(), c_size_t()
        self.dave.lib.daveSessionGetLastEpochAuthenticator(self.handle, byref(data), byref(length))
        try:
            return bytes(ctypes.string_at(data, length.value)) if data else b""
        finally:
            if data:
                self.dave.free(data)

    def protocol_version(self):
        return int(self.dave.lib.daveSessionGetProtocolVersion(self.handle))

    def __del__(self):
        if getattr(self, "handle", None):
            self.dave.lib.daveSessionDestroy(self.handle)
            self.handle = None


class KeyRatchet:
    def __init__(self, dave, handle):
        self.dave = dave
        self.handle = handle

    def __del__(self):
        if getattr(self, "handle", None):
            self.dave.lib.daveKeyRatchetDestroy(self.handle)
            self.handle = None


class Encryptor:
    def __init__(self, dave):
        self.dave = dave
        self.handle = dave.lib.daveEncryptorCreate()
        if not self.handle:
            raise RuntimeError("daveEncryptorCreate returned NULL")

    def set_key_ratchet(self, ratchet):
        self.dave.lib.daveEncryptorSetKeyRatchet(self.handle, ratchet.handle)

    def set_passthrough(self, enabled):
        self.dave.lib.daveEncryptorSetPassthroughMode(self.handle, bool(enabled))

    def assign_ssrc(self, ssrc, codec):
        self.dave.lib.daveEncryptorAssignSsrcToCodec(self.handle, ssrc, codec)

    def encrypt(self, media_type, ssrc, frame):
        capacity = self.dave.lib.daveEncryptorGetMaxCiphertextByteSize(self.handle, media_type, len(frame))
        out = create_string_buffer(max(1, capacity))
        written = c_size_t()
        src, size = _buffer(frame)
        code = self.dave.lib.daveEncryptorEncrypt(self.handle, media_type, ssrc, cast(src, BytePtr), size,
                                                 cast(out, BytePtr), capacity, byref(written))
        if code != RESULT_SUCCESS:
            raise RuntimeError(f"daveEncryptorEncrypt failed with result code {code}")
        return out.raw[:written.value]

    def __del__(self):
        if getattr(self, "handle", None):
            self.dave.lib.daveEncryptorDestroy(self.handle)
            self.handle = None


class Decryptor:
    def __init__(self, dave):
        self.dave = dave
        self.handle = dave.lib.daveDecryptorCreate()
        if not self.handle:
            raise RuntimeError("daveDecryptorCreate returned NULL")

    def transition_to_key_ratchet(self, ratchet):
        self.dave.lib.daveDecryptorTransitionToKeyRatchet(self.handle, ratchet.handle)

    def transition_to_passthrough(self, enabled):
        self.dave.lib.daveDecryptorTransitionToPassthroughMode(self.handle, bool(enabled))

    def decrypt(self, media_type, frame):
        capacity = self.dave.lib.daveDecryptorGetMaxPlaintextByteSize(self.handle, media_type, len(frame))
        out = create_string_buffer(max(1, capacity))
        written = c_size_t()
        src, size = _buffer(frame)
        code = self.dave.lib.daveDecryptorDecrypt(self.handle, media_type, cast(src, BytePtr), size,
                                                 cast(out, BytePtr), capacity, byref(written))
        if code != RESULT_SUCCESS:
            raise RuntimeError(f"daveDecryptorDecrypt failed with result code {code}")
        return out.raw[:written.value]

    def __del__(self):
        if getattr(self, "handle", None):
            self.dave.lib.daveDecryptorDestroy(self.handle)
            self.handle = None
