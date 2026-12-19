"""Unified profile parsing data structures shared by X and Pixiv adapters.

These models deliberately reuse the existing image-post wire format so the
WinUI image workspace can display ordinary posts and profile pages without a
second rendering pipeline. Profile-only fields are optional and serialized
with camelCase aliases.
"""
from __future__ import annotations

from typing import Dict, List, Literal
import time

from pydantic import BaseModel, Field


class ProfileError(RuntimeError):
    """Stable profile error carrying the same bracket code as MediaError."""

    def __init__(self, code: str, message: str, *, retry_after: float = 0.0,
                 wait_until: int = 0, warning_id: str = "", lane: str = ""):
        self.code = code
        self.safe_message = message
        self.retry_after = retry_after
        self.wait_until = wait_until
        self.warning_id = warning_id
        self.lane = lane
        super().__init__(f'[{code}] {message}')


class ProfileResource(BaseModel):
    id: str
    url: str
    width: int = 0
    height: int = 0
    original: bool = False
    watermark: str = "UNCONFIRMED"
    headers: Dict[str, str] = Field(default_factory=dict)
    kind: str = "IMAGE"
    source_title: str = Field("", alias="sourceTitle")
    preview_url: str = Field("", alias="previewUrl")
    artwork_id: str = Field("", alias="artworkId")
    tweet_id: str = Field("", alias="tweetId")

    model_config = {"populate_by_name": True}


class ProfileArtwork(BaseModel):
    id: str
    title: str = ""
    author: str = ""
    url: str = ""
    kind: str = "IMAGE"
    resource_ids: List[str] = Field(default_factory=list, alias="resourceIds")
    page_count: int = Field(0, alias="pageCount")

    model_config = {"populate_by_name": True}


class ImagePost(BaseModel):
    platform: str
    url: str
    content_id: str = Field("", alias="contentId")
    content_kind: str = Field("IMAGE_POST", alias="contentKind")
    title: str
    author: str = ""
    avatar_url: str = Field("", alias="avatarUrl")
    description: str = ""
    resources: List[ProfileResource] = Field(default_factory=list)
    artworks: List[ProfileArtwork] = Field(default_factory=list)
    route: str = ""
    profile_user_id: str = Field("", alias="profileUserId")
    profile_cursor: str = Field("", alias="profileCursor")
    profile_complete: bool = Field(True, alias="profileComplete")
    artist_user_id: str = Field("", alias="artistUserId")
    artist_artwork_ids: List[str] = Field(default_factory=list, alias="artistArtworkIds")
    artist_offset: int = Field(0, alias="artistOffset")
    artist_complete: bool = Field(True, alias="artistComplete")
    resolved_at: int = Field(default_factory=lambda: int(time.time() * 1000), alias="resolvedAt")
    extra: Dict[str, object] = Field(default_factory=dict)

    model_config = {"populate_by_name": True}

    def public_dict(self) -> dict:
        """Serialize with both canonical image fields and profile metadata."""
        data = self.model_dump(by_alias=True)
        data["contentKind"] = "IMAGE_POST"
        return data


class ProfileParseJob(BaseModel):
    id: str
    url: str
    canonical_url: str = Field("", alias="canonicalUrl")
    platform: str = ""
    route: str = ""
    status: Literal["queued", "resolving", "partial", "completed", "waiting", "cancelled", "failed"] = "queued"
    state_detail: str = Field("", alias="stateDetail")
    error_code: str = Field("", alias="errorCode")
    error_message: str = Field("", alias="errorMessage")
    title: str = ""
    author: str = ""
    avatar_url: str = Field("", alias="avatarUrl")
    description: str = ""
    profile_user_id: str = Field("", alias="profileUserId")
    profile_handle: str = Field("", alias="profileHandle")
    artist_artwork_ids: List[str] = Field(default_factory=list, alias="artistArtworkIds")
    artist_offset: int = Field(0, alias="artistOffset")
    artist_complete: bool = Field(True, alias="artistComplete")
    cursor: str = ""
    complete: bool = False
    total_works: int = Field(0, alias="totalWorks")
    processed_works: int = Field(0, alias="processedWorks")
    total_resources: int = Field(0, alias="totalResources")
    progress: float = 0.0
    page_count: int = Field(0, alias="pageCount")
    resources: List[ProfileResource] = Field(default_factory=list)
    artworks: List[ProfileArtwork] = Field(default_factory=list)
    can_resume: bool = Field(True, alias="canResume")
    resumable: bool = Field(True, alias="resumable")
    waiting_reason: str = Field("", alias="waitingReason")
    wait_until: int = Field(0, alias="waitUntil")
    warning_id: str = Field("", alias="warningId")
    protection: Dict[str, object] = Field(default_factory=dict)
    account_id: str = Field("", alias="accountId")
    account_scope: str = Field("", alias="accountScope")
    scope_key: str = Field("", alias="scopeKey")
    proxy_url: str = Field("", alias="proxyUrl")
    created_at: int = Field(default_factory=lambda: int(time.time() * 1000), alias="createdAt")
    updated_at: int = Field(default_factory=lambda: int(time.time() * 1000), alias="updatedAt")
    attempt: int = Field(0, alias="attempt")
    running: bool = False
    page_limit: int = Field(100, alias="pageLimit")
    idempotency_key: str = Field("", alias="idempotencyKey")
    submissions: Dict[str, List[str]] = Field(default_factory=dict)

    model_config = {"populate_by_name": True}


class ProfileParseRequest(BaseModel):
    url: str
    account_id: str = Field("", alias="accountId")
    page_limit: int = Field(100, ge=1, le=100, alias="pageLimit")
    idempotency_key: str = Field("", alias="idempotencyKey")
    client_source: str = Field("winui", alias="clientSource")

    model_config = {"populate_by_name": True}


class ProfileDownloadRequest(BaseModel):
    selected_ids: List[str] = Field(default_factory=list, alias="selectedIds")
    archive: bool = False
    animation_format: Literal["ugoira_gif", "ugoira_mp4", "ugoira_zip"] = Field("ugoira_gif", alias="animationFormat")
    client_source: str = Field("winui", alias="clientSource")
    idempotency_key: str = Field("", alias="idempotencyKey")
    duplicate_policy: str = Field("rename", alias="duplicatePolicy")

    model_config = {"populate_by_name": True}
