/**
 * 软件更新弹窗与检查反馈控制器（基于 GitHub Releases）
 * - 收到新版本通知时弹出独立模态窗，清晰呈现当前版本 → 新版本、发布时间、包体大小与更新内容
 * - 安全渲染 Markdown 更新日志（纯 DOM 构造，绝不注入未转义 HTML）
 * - 支持一键下载并自动拉起新版安装程序无损升级，实时显示进度/速率、取消下载、忽略此版本与直达发布页
 */
(function (global) {
  "use strict";

  function formatBytes(bytes) {
    const n = Number(bytes) || 0;
    if (n <= 0) return "";
    if (n < 1024) return `${n} B`;
    if (n < 1024 * 1024) return `${(n / 1024).toFixed(1)} KB`;
    return `${(n / (1024 * 1024)).toFixed(2)} MB`;
  }

  function formatDateShort(iso) {
    if (!iso) return "";
    const d = new Date(iso);
    if (Number.isNaN(d.getTime())) return "";
    const y = d.getFullYear();
    const m = String(d.getMonth() + 1).padStart(2, "0");
    const day = String(d.getDate()).padStart(2, "0");
    return `${y}-${m}-${day}`;
  }

  function appendInlineMarkdown(parent, text) {
    /* 仅解析 **加粗** 与 `代码` 两种安全行内格式，其余文本一律走 textContent */
    const tokenRe = /(\*\*[^*]+\*\*|`[^`]+`)/g;
    let last = 0;
    let m;
    while ((m = tokenRe.exec(text)) !== null) {
      if (m.index > last) {
        parent.appendChild(document.createTextNode(text.slice(last, m.index)));
      }
      const raw = m[0];
      if (raw.startsWith("**") && raw.endsWith("**")) {
        const strong = document.createElement("strong");
        strong.textContent = raw.slice(2, -2);
        parent.appendChild(strong);
      } else if (raw.startsWith("`") && raw.endsWith("`")) {
        const code = document.createElement("code");
        code.className = "upd-notes-code";
        code.textContent = raw.slice(1, -1);
        parent.appendChild(code);
      }
      last = m.index + raw.length;
    }
    if (last < text.length) {
      parent.appendChild(document.createTextNode(text.slice(last)));
    }
  }

  function renderReleaseNotes(container, rawMarkdown) {
    container.textContent = "";
    const cleaned = String(rawMarkdown || "")
      .replace(/\r\n/g, "\n")
      /* 隐藏正文末尾可能附带的纯 SHA256 校验行，保持用户阅读清爽 */
      .replace(/^\s*sha[-_\s]?256\s*[:：=]\s*`?[0-9a-fA-F]{64}`?\s*$/gim, "")
      .trim();

    if (!cleaned) {
      const p = document.createElement("p");
      p.className = "upd-notes-p";
      p.textContent = "本次更新包含功能改进、稳定性优化与问题修复。";
      container.appendChild(p);
      return;
    }

    const lines = cleaned.split("\n");
    let currentList = null;

    const flushList = () => {
      if (currentList) {
        container.appendChild(currentList);
        currentList = null;
      }
    };

    for (const rawLine of lines) {
      const line = rawLine.trim();
      if (!line) {
        flushList();
        continue;
      }

      const heading = line.match(/^#{1,4}\s+(.+)$/);
      if (heading) {
        flushList();
        const h = document.createElement("div");
        h.className = "upd-notes-h";
        appendInlineMarkdown(h, heading[1].trim());
        container.appendChild(h);
        continue;
      }

      const bullet = line.match(/^(?:[-*•]|\d+\.)\s+(.+)$/);
      if (bullet) {
        if (!currentList) {
          currentList = document.createElement("ul");
          currentList.className = "upd-notes-list";
        }
        const li = document.createElement("li");
        appendInlineMarkdown(li, bullet[1].trim());
        currentList.appendChild(li);
        continue;
      }

      flushList();
      const p = document.createElement("p");
      p.className = "upd-notes-p";
      appendInlineMarkdown(p, line);
      container.appendChild(p);
    }

    flushList();
  }

  function createUpdater(opts) {
    const el = {
      backdrop: document.getElementById("update-backdrop"),
      modal: document.getElementById("update-modal"),
      title: document.getElementById("upd-title"),
      meta: document.getElementById("upd-meta"),
      closeBtn: document.getElementById("upd-close"),
      curVer: document.getElementById("upd-cur-ver"),
      newVer: document.getElementById("upd-new-ver"),
      sizeBadge: document.getElementById("upd-size-badge"),
      notes: document.getElementById("upd-notes"),
      progressWrap: document.getElementById("upd-progress-wrap"),
      progressMsg: document.getElementById("upd-progress-msg"),
      progressPct: document.getElementById("upd-progress-pct"),
      progressBar: document.getElementById("upd-progress-bar"),
      progressMeta: document.getElementById("upd-progress-meta"),
      cancelDlBtn: document.getElementById("upd-cancel-dl"),
      errorBox: document.getElementById("upd-error"),
      skipBtn: document.getElementById("upd-skip-btn"),
      releaseLinkBtn: document.getElementById("upd-release-link"),
      laterBtn: document.getElementById("upd-later-btn"),
      nowBtn: document.getElementById("upd-now-btn"),
      toast: document.getElementById("fids-toast"),
      ctxUpdateLabel: document.getElementById("ctx-update-label"),
      ctxUpdateBadge: document.getElementById("ctx-update-badge")
    };

    let open = false;
    let downloading = false;
    let launching = false;
    let latestInfo = null;
    let toastTimer = 0;

    function showToast(text, isError) {
      if (!el.toast) return;
      if (toastTimer) {
        clearTimeout(toastTimer);
        toastTimer = 0;
      }
      el.toast.textContent = text;
      el.toast.classList.toggle("is-error", Boolean(isError));
      el.toast.classList.add("is-show");
      el.toast.setAttribute("aria-hidden", "false");
      toastTimer = window.setTimeout(() => {
        el.toast.classList.remove("is-show");
        el.toast.setAttribute("aria-hidden", "true");
        toastTimer = 0;
      }, isError ? 4200 : 3000);
    }

    function setError(message) {
      if (!el.errorBox) return;
      if (message) {
        el.errorBox.textContent = message;
        el.errorBox.classList.remove("is-hidden");
      } else {
        el.errorBox.textContent = "";
        el.errorBox.classList.add("is-hidden");
      }
    }

    function setDownloadState(active) {
      downloading = active;
      if (el.progressWrap) el.progressWrap.classList.toggle("is-hidden", !active);
      if (el.nowBtn) {
        el.nowBtn.disabled = active || launching;
        if (active) el.nowBtn.textContent = "下载中…";
        else if (launching) el.nowBtn.textContent = "正在重启更新…";
        else el.nowBtn.textContent = latestInfo && latestInfo.downloadUrl ? "立即更新" : "前往下载页 ↗";
      }
      if (el.skipBtn) el.skipBtn.disabled = active || launching;
      if (el.laterBtn) el.laterBtn.disabled = launching;
      if (el.closeBtn) el.closeBtn.disabled = launching;
    }

    function openModal(info) {
      if (!el.backdrop || !info) return;
      latestInfo = info;
      launching = false;
      setError("");
      setDownloadState(false);

      const cur = info.currentVersion || "1.0.0";
      const next = info.latestVersion || cur;
      const titleText = info.releaseName && info.releaseName !== `v${next}` && info.releaseName !== next
        ? `发现新版本 · ${info.releaseName}`
        : `发现新版本 v${next}`;
      if (el.title) el.title.textContent = titleText;

      const metaParts = [];
      const pubDate = formatDateShort(info.publishedAt);
      if (pubDate) metaParts.push(`发布于 ${pubDate}`);
      if (info.hasSha256) metaParts.push("SHA-256 校验");
      metaParts.push("升级自动保留配置");
      if (el.meta) el.meta.textContent = metaParts.join(" · ");

      if (el.curVer) el.curVer.textContent = `v${cur}`;
      if (el.newVer) el.newVer.textContent = `v${next}`;

      const sz = formatBytes(info.assetSize);
      if (el.sizeBadge) {
        if (sz) {
          el.sizeBadge.textContent = `安装包 ${sz}`;
          el.sizeBadge.classList.remove("is-hidden");
        } else {
          el.sizeBadge.classList.add("is-hidden");
        }
      }

      if (el.notes) renderReleaseNotes(el.notes, info.releaseNotes);
      if (el.nowBtn) {
        el.nowBtn.textContent = info.downloadUrl ? "立即更新" : "前往下载页 ↗";
        el.nowBtn.disabled = false;
      }

      open = true;
      el.backdrop.classList.add("is-open");
      el.backdrop.setAttribute("aria-hidden", "false");
      if (opts.onOpenChange) opts.onOpenChange(true);
    }

    function closeModal() {
      if (!open || launching) return;
      if (downloading && opts.onCancelDownload) {
        opts.onCancelDownload();
      }
      open = false;
      downloading = false;
      el.backdrop.classList.remove("is-open");
      el.backdrop.setAttribute("aria-hidden", "true");
      if (opts.onOpenChange) opts.onOpenChange(false);
    }

    function syncContextBadge(info) {
      const hasNew = Boolean(info && info.hasUpdate);
      if (el.ctxUpdateBadge) {
        el.ctxUpdateBadge.classList.toggle("is-hidden", !hasNew);
        if (hasNew) el.ctxUpdateBadge.textContent = `v${info.latestVersion}`;
      }
      if (el.ctxUpdateLabel) {
        el.ctxUpdateLabel.textContent = hasNew ? "发现新版本（点击更新）" : "检查软件更新";
      }
    }

    function handleCheckResult(msg) {
      if (!msg || typeof msg !== "object") return;
      if (msg.hasUpdate) {
        latestInfo = msg;
      }
      syncContextBadge(msg.hasUpdate ? msg : null);

      if (opts.onStatusUpdate) {
        opts.onStatusUpdate(msg);
      }

      if (msg.hasUpdate && msg.shouldPopup) {
        openModal(msg);
        return;
      }

      if (msg.manual) {
        if (!msg.ok && msg.error) {
          showToast(msg.error, true);
        } else if (msg.noReleaseYet) {
          showToast(`当前已是最新版本 v${msg.currentVersion}（暂未发布线上更新）`, false);
        } else {
          showToast(`当前已是最新版本 v${msg.currentVersion}`, false);
        }
      }
    }

    function handleDownloadProgress(msg) {
      if (!msg || typeof msg !== "object") return;

      if (msg.error) {
        launching = false;
        setDownloadState(false);
        setError(msg.error);
        return;
      }

      if (msg.cancelled) {
        launching = false;
        setDownloadState(false);
        setError("");
        showToast("已取消更新下载", false);
        return;
      }

      if (!downloading) setDownloadState(true);
      setError("");

      const pct = Math.max(0, Math.min(100, Number(msg.percent) || 0));
      if (el.progressMsg) el.progressMsg.textContent = msg.message || "正在下载安装包…";
      if (el.progressPct) el.progressPct.textContent = `${pct}%`;
      if (el.progressBar) el.progressBar.style.width = `${pct}%`;

      if (el.progressMeta) {
        const parts = [];
        const dl = formatBytes(msg.downloadedBytes);
        const tot = formatBytes(msg.totalBytes);
        if (dl && tot) parts.push(`${dl} / ${tot}`);
        else if (dl) parts.push(dl);
        const spd = formatBytes(msg.speedBytesPerSec);
        if (spd && msg.stage === "downloading") parts.push(`${spd}/s`);
        el.progressMeta.textContent = parts.join(" · ");
      }

      if (msg.done || msg.stage === "launching") {
        launching = true;
        if (el.cancelDlBtn) el.cancelDlBtn.classList.add("is-hidden");
        if (el.nowBtn) {
          el.nowBtn.disabled = true;
          el.nowBtn.textContent = "正在启动安装程序…";
        }
        if (el.laterBtn) el.laterBtn.disabled = true;
        if (el.closeBtn) el.closeBtn.disabled = true;
      } else if (el.cancelDlBtn) {
        el.cancelDlBtn.classList.remove("is-hidden");
      }
    }

    if (el.closeBtn) el.closeBtn.addEventListener("click", closeModal);
    if (el.laterBtn) el.laterBtn.addEventListener("click", closeModal);
    if (el.backdrop) {
      el.backdrop.addEventListener("pointerdown", (e) => {
        if (e.target === el.backdrop && !downloading && !launching) {
          closeModal();
        }
      });
    }

    if (el.skipBtn) {
      el.skipBtn.addEventListener("click", () => {
        if (!latestInfo || downloading || launching) return;
        if (opts.onSkipVersion) opts.onSkipVersion(latestInfo.latestVersion);
        showToast(`已忽略 v${latestInfo.latestVersion}，后续有更新版本时仍会提醒`, false);
        closeModal();
      });
    }

    if (el.releaseLinkBtn) {
      el.releaseLinkBtn.addEventListener("click", () => {
        if (latestInfo && latestInfo.releaseUrl && opts.onOpenExternalUrl) {
          opts.onOpenExternalUrl(latestInfo.releaseUrl);
        }
      });
    }

    if (el.cancelDlBtn) {
      el.cancelDlBtn.addEventListener("click", () => {
        if (downloading && !launching && opts.onCancelDownload) {
          opts.onCancelDownload();
        }
      });
    }

    if (el.nowBtn) {
      el.nowBtn.addEventListener("click", () => {
        if (!latestInfo || downloading || launching) return;
        if (!latestInfo.downloadUrl) {
          if (latestInfo.releaseUrl && opts.onOpenExternalUrl) {
            opts.onOpenExternalUrl(latestInfo.releaseUrl);
          }
          return;
        }
        setError("");
        setDownloadState(true);
        if (el.progressPct) el.progressPct.textContent = "0%";
        if (el.progressBar) el.progressBar.style.width = "0%";
        if (el.progressMsg) el.progressMsg.textContent = "正在连接 GitHub 下载安装包…";
        if (el.progressMeta) el.progressMeta.textContent = "";
        if (opts.onStartDownload) opts.onStartDownload();
      });
    }

    return {
      open: openModal,
      close: closeModal,
      isOpen: () => open,
      getLatestInfo: () => latestInfo,
      handleCheckResult,
      handleDownloadProgress,
      showToast
    };
  }

  global.FIDS_UPDATER = {
    createUpdater
  };
})(window);
