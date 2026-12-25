$(document).ready(function () {
    function escapeHtml(value) {
        if (value === null || value === undefined) return "";
        return String(value)
            .replace(/&/g, "&amp;")
            .replace(/</g, "&lt;")
            .replace(/>/g, "&gt;")
            .replace(/"/g, "&quot;")
            .replace(/'/g, "&#39;");
    }

    let sharedAudioCtx = null;

    function ensureAudioContext() {
        const AudioCtx = window.AudioContext || window.webkitAudioContext;
        if (!AudioCtx) return null;
        if (!sharedAudioCtx) {
            sharedAudioCtx = new AudioCtx();
        }
        if (sharedAudioCtx.state === "suspended") {
            sharedAudioCtx.resume().catch(function () { /* ignore */ });
        }
        return sharedAudioCtx;
    }

    // Synthesizes a resonant bell note using layered harmonic partials (fundamental + octave + bell overtone)
    function playBellNote(ctx, destination, freq, startTime, duration, volume) {
        const partials = [
            { mult: 1.0, type: "sine", weight: 1.0, decayRatio: 1.0 },
            { mult: 2.0, type: "triangle", weight: 0.35, decayRatio: 0.7 },
            { mult: 3.0, type: "sine", weight: 0.14, decayRatio: 0.45 }
        ];

        partials.forEach(function (p) {
            const osc = ctx.createOscillator();
            const gain = ctx.createGain();
            const partDuration = duration * p.decayRatio;

            osc.type = p.type;
            osc.frequency.setValueAtTime(freq * p.mult, startTime);

            gain.gain.setValueAtTime(0.0001, startTime);
            gain.gain.exponentialRampToValueAtTime(Math.max(0.0002, volume * p.weight), startTime + 0.015);
            gain.gain.exponentialRampToValueAtTime(0.0001, startTime + partDuration);

            osc.connect(gain);
            gain.connect(destination);

            osc.start(startTime);
            osc.stop(startTime + partDuration + 0.02);
        });
    }

    function playDing(variant) {
        if (!(audioUnlocked || (navigator.userActivation && navigator.userActivation.hasBeenActive))) {
            return;
        }
        try {
            const ctx = ensureAudioContext();
            if (!ctx) return;

            const triggerPlayback = function () {
                const now = ctx.currentTime + 0.02;
                const master = ctx.createGain();
                master.gain.setValueAtTime(0.5, now);

                // Compressor keeps the chime loud and crisp without ever clipping laptop speakers
                const compressor = ctx.createDynamicsCompressor();
                compressor.threshold.setValueAtTime(-12, now);
                compressor.ratio.setValueAtTime(6, now);
                master.connect(compressor);
                compressor.connect(ctx.destination);

                if (variant === "urgent") {
                    // Distinct 3-pulse clinical alert for NEWS2 deterioration (~2.0s)
                    [
                        { freq: 880.00, start: 0.00, dur: 0.30, vol: 0.55 },
                        { freq: 1318.51, start: 0.18, dur: 0.45, vol: 0.60 },
                        { freq: 880.00, start: 0.65, dur: 0.30, vol: 0.55 },
                        { freq: 1318.51, start: 0.83, dur: 0.45, vol: 0.60 },
                        { freq: 880.00, start: 1.30, dur: 0.30, vol: 0.55 },
                        { freq: 1318.51, start: 1.48, dur: 0.65, vol: 0.65 }
                    ].forEach(function (n) {
                        playBellNote(ctx, master, n.freq, now + n.start, n.dur, n.vol);
                    });
                } else {
                    // Rich hospital desk chime: ascending C-major bell arpeggio + attention-getting repeat (~2.2s)
                    [
                        { freq: 523.25, start: 0.00, dur: 0.55, vol: 0.50 }, // C5
                        { freq: 659.25, start: 0.18, dur: 0.55, vol: 0.52 }, // E5
                        { freq: 783.99, start: 0.36, dur: 0.65, vol: 0.55 }, // G5
                        { freq: 1046.50, start: 0.54, dur: 0.85, vol: 0.62 }, // C6
                        { freq: 783.99, start: 1.15, dur: 0.55, vol: 0.52 }, // G5 (repeat)
                        { freq: 1046.50, start: 1.35, dur: 0.95, vol: 0.65 }  // C6 (resonant finish)
                    ].forEach(function (n) {
                        playBellNote(ctx, master, n.freq, now + n.start, n.dur, n.vol);
                    });
                }
            };

            if (ctx.state === "suspended") {
                ctx.resume().then(triggerPlayback).catch(function () { /* ignore */ });
            } else {
                triggerPlayback();
            }
        } catch (_) {
            /* Web Audio unavailable or blocked gracefully */
        }
    }

    function showToast(htmlContent, options) {
        const msgEl = document.getElementById("notificationMessage");
        const toastEl = document.getElementById("notificationToast");
        if (!msgEl || !toastEl || typeof bootstrap === "undefined") return;
        msgEl.innerHTML = htmlContent;
        const toast = new bootstrap.Toast(toastEl, options || { autohide: true, delay: 5000 });
        toast.show();
    }

    function showDeteriorationAlert(payload) {
        const name = escapeHtml(payload.patientName || ("Patient #" + payload.patientId));
        const msg = escapeHtml(payload.message || "Acute NEWS2 deterioration detected.");
        const delta = escapeHtml(payload.delta);
        const prev = escapeHtml(payload.previousScore);
        const curr = escapeHtml(payload.currentScore);

        playDing("urgent");

        let container = document.getElementById("deterioration-alert-container");
        if (!container) {
            container = document.createElement("div");
            container.id = "deterioration-alert-container";
            container.className = "toast-container position-fixed top-0 end-0 p-3";
            container.style.zIndex = "1095";
            document.body.appendChild(container);
        }

        const toastEl = document.createElement("div");
        toastEl.className = "toast border-danger border-2 shadow-lg";
        toastEl.setAttribute("role", "alert");
        toastEl.setAttribute("aria-live", "assertive");
        toastEl.setAttribute("aria-atomic", "true");
        toastEl.innerHTML = `
            <div class="toast-header bg-danger text-white">
                <i class="bi bi-exclamation-octagon-fill me-2"></i>
                <strong class="me-auto">Deterioration Alert (+${delta} NEWS2)</strong>
                <button type="button" class="btn-close btn-close-white" data-bs-dismiss="toast" aria-label="Close"></button>
            </div>
            <div class="toast-body">
                <div class="fw-bold mb-1">${name} (Score: ${prev} &rarr; ${curr})</div>
                <div class="small text-danger">${msg}</div>
            </div>`;
        container.appendChild(toastEl);

        if (typeof bootstrap !== "undefined") {
            const toast = new bootstrap.Toast(toastEl, { autohide: false });
            toastEl.addEventListener("hidden.bs.toast", () => toastEl.remove());
            toast.show();
        }
    }

    function removeAppointmentRow(appointmentId) {
        const row = document.getElementById("appointment-row-" + appointmentId);
        if (row) {
            row.style.transition = "opacity 0.5s ease, transform 0.5s ease";
            row.style.opacity = "0";
            row.style.transform = "translateX(20px)";
            setTimeout(() => row.remove(), 500);
        }
    }

    function updateAppointmentRowBadge(appointmentId, label, badgeClass) {
        const row = document.getElementById("appointment-row-" + appointmentId);
        if (!row) return;
        row.style.opacity = "1";
        row.style.transform = "none";
        const badge = row.querySelector(".appointment-status-badge") || row.querySelector(".badge");
        if (badge) {
            badge.className = "badge appointment-status-badge " + badgeClass;
            badge.textContent = label;
        }
    }

    let audioUnlocked = false;
    const unlockAudio = function () {
        audioUnlocked = true;
        ensureAudioContext();
    };
    window.addEventListener('pointerdown', unlockAudio, { once: true });
    window.addEventListener('keydown', unlockAudio, { once: true });

    if (window.MySignalRGroupId && window.MySignalRGroupId !== "") {
        const connection = new signalR.HubConnectionBuilder()
            .withUrl("/notificationHub")
            .withAutomaticReconnect()
            .build();

        function joinDoctorGroup() {
            return connection.invoke("JoinDoctorGroup", window.MySignalRGroupId.toString())
                .catch(function (err) {
                    console.error("Error joining doctor group: ", err.toString());
                });
        }

        // Distinct typed lifecycle events
        connection.on("ConsultationCompleted", function (payload) {
            const appointmentId = payload && payload.appointmentId;
            const patientName = (payload && payload.patientName) || "Patient";
            playDing();
            showToast(`<b>${escapeHtml(patientName)}</b> has finished their consultation.<br>Please prepare the next patient!`);
            if (appointmentId != null) removeAppointmentRow(appointmentId);
        });

        connection.on("PatientReturnedToQueue", function (payload) {
            const appointmentId = payload && payload.appointmentId;
            const patientName = (payload && payload.patientName) || "Patient";
            playDing();
            showToast(`<b>${escapeHtml(patientName)}</b> was returned to the waiting room queue.`);
            // Update row status instead of deleting the assistant's queue row
            if (appointmentId != null) {
                updateAppointmentRowBadge(appointmentId, "Scheduled", "bg-primary");
            }
        });

        connection.on("ConsultationCancelled", function (payload) {
            const appointmentId = payload && payload.appointmentId;
            const patientName = (payload && payload.patientName) || "Patient";
            const reason = payload && payload.reason ? ` (${escapeHtml(payload.reason)})` : "";
            showToast(`Consultation for <b>${escapeHtml(patientName)}</b> was cancelled${reason}.`);
            if (appointmentId != null) {
                updateAppointmentRowBadge(appointmentId, "Cancelled", "bg-secondary");
            }
        });

        // Legacy fallback handler (kept for backward compatibility with older server messages)
        connection.on("ReceiveNotification", function (appointmentId, patientName) {
            playDing();
            showToast(`<b>${escapeHtml(patientName)}</b> has finished their consultation.<br>Please prepare the next patient!`);
            removeAppointmentRow(appointmentId);
        });

        // Live acute NEWS2 deterioration alert (persistent danger toast)
        connection.on("DeteriorationAlert", function (payload) {
            if (!payload) return;
            showDeteriorationAlert(payload);
        });

        // Live acuity queue re-rank & EWT update (replaces redundant N-call PatientWaitTimeUpdated loop)
        connection.on("QueueOrderUpdated", function (payload) {
            if (!payload || !Array.isArray(payload.queue)) return;

            payload.queue.forEach(function (item) {
                const row = document.getElementById("appointment-row-" + item.appointmentId);
                if (!row) return;

                const rankEl = row.querySelector(".queue-rank-badge");
                if (rankEl) {
                    rankEl.textContent = "#" + item.queueRank;
                }
                const waitEl = row.querySelector(".queue-ewt-text");
                if (waitEl) {
                    waitEl.textContent = item.estimatedWaitMinutes + " min wait";
                }
                if (row.parentElement) {
                    row.parentElement.appendChild(row);
                }
            });
        });

        connection.on("PatientSentIn", function (payload) {
            if (window.UserRole !== "Doctor") return;

            const emptyState = document.getElementById("empty-state-message");
            if (emptyState) emptyState.style.display = "none";

            const container = document.getElementById("active-consultations-container");
            if (!container) {
                console.error("active-consultations-container not found in DOM");
                return;
            }

            const safeId = escapeHtml(payload.id);
            const safePatientId = escapeHtml(payload.patientId);
            const safeDoctorId = escapeHtml(payload.doctorId);
            const safeTime = escapeHtml(payload.time);
            const safePatientName = escapeHtml(payload.patientName);
            const safeUhid = escapeHtml(payload.uhid);
            const safeReason = escapeHtml(payload.reason);

            const col = document.createElement("div");
            col.className = "col-12 fade-in-card";
            col.id = "consultation-card-" + payload.id;
            col.dataset.patientId = payload.patientId;

            const tokenElement = document.querySelector('input[name="__RequestVerificationToken"]');
            const tokenValue = escapeHtml(tokenElement ? tokenElement.value : '');

            let triageHtml = '';
            if (payload.triage) {
                const triageClass = payload.triage === 'Emergency' ? 'danger' : (payload.triage === 'Urgent' ? 'warning' : 'success');
                triageHtml = `
                    <div class="mb-3">
                        <span class="badge bg-${triageClass} bg-opacity-10 text-${triageClass} border border-${triageClass}-subtle mb-2">
                            <i class="bi bi-clipboard2-pulse me-1"></i> Triage: ${escapeHtml(payload.triage)}
                        </span>
                        <div class="small text-muted">${escapeHtml(payload.vitalsSummary || '')}</div>
                    </div>`;
            }

            col.innerHTML = `
                <div class="pro-card h-100 border-start border-4 border-primary">
                    <div class="row g-0">
                        <div class="col-md-7 pe-md-4 mb-4 mb-md-0">
                            <div class="d-flex justify-content-between align-items-center mb-3">
                                <span class="badge bg-primary">In Consultation</span>
                                <small class="text-muted"><i class="bi bi-clock"></i> Sent in ${safeTime}</small>
                            </div>

                            <h4 class="fw-bold text-primary mb-1">${safePatientName}</h4>
                            <p class="text-muted mb-2"><i class="bi bi-person-badge"></i> UHID: ${safeUhid}</p>
                            ${triageHtml}

                            <div class="bg-light p-3 rounded mb-4">
                                <h6 class="fw-bold mb-2 text-muted">Reason for Visit:</h6>
                                <p class="mb-0">${safeReason}</p>
                            </div>

                            <div class="d-grid gap-2 mb-3">
                                <a href="/DoctorDashboard/Cockpit/${safeId}" class="btn btn-primary text-start">
                                    <i class="bi bi-speedometer2 me-2"></i> Open Clinical Cockpit
                                </a>
                                <a href="/MedicalRecords/Create?patientId=${safePatientId}&doctorId=${safeDoctorId}&appointmentId=${safeId}" class="btn btn-outline-primary text-start">
                                    <i class="bi bi-file-medical me-2"></i> Add Medical Record
                                </a>
                                <a href="/Prescriptions/Create?patientId=${safePatientId}&doctorId=${safeDoctorId}" class="btn btn-outline-primary text-start">
                                    <i class="bi bi-capsule me-2"></i> Write Prescription
                                </a>
                            </div>

                            <div class="d-flex justify-content-start pt-3 border-top">
                                <form action="/DoctorDashboard/MarkCompleted/${safeId}" method="post" style="display:inline;">
                                    <input name="__RequestVerificationToken" type="hidden" value="${tokenValue}">
                                    <button type="submit" class="btn btn-success px-4" title="Finish Consultation">
                                        <i class="bi bi-check2-circle me-1"></i> Mark Completed
                                    </button>
                                </form>
                            </div>
                        </div>

                        <div class="col-md-5 ps-md-4 border-start-md ai-review-panel">
                            <h6 class="text-muted text-uppercase small fw-bold mb-3"><i class="bi bi-robot me-1"></i> AI Review</h6>
                            <div class="ai-review-loading text-center text-muted py-4">
                                <div class="spinner-border spinner-border-sm mb-2"></div>
                                <p class="small mb-0">Generating summary&hellip;</p>
                            </div>
                            <div class="ai-review-empty text-center text-muted py-4 small d-none">No AI draft available for this visit.</div>
                            <div class="ai-review-content d-none"></div>
                        </div>
                    </div>
                </div>
            `;
            col.style.opacity = "0";
            col.style.transform = "translateY(20px)";
            col.style.transition = "opacity 0.5s ease, transform 0.5s ease";
            container.appendChild(col);

            setTimeout(() => {
                col.style.opacity = "1";
                col.style.transform = "translateY(0)";
            }, 50);
        });

        connection.on("ArrivalAiReady", function (payload) {
            if (window.UserRole !== "Doctor") return;

            const panel = document.querySelector('[data-patient-id="' + payload.patientId + '"] .ai-review-panel');
            if (!panel) return;

            fetch("/AiReview/RenderSuggestion/" + payload.suggestionId + "?compact=true&returnUrl=" + encodeURIComponent(window.location.pathname))
                .then(r => {
                    if (!r.ok) throw new Error("HTTP " + r.status);
                    return r.text();
                })
                .then(html => {
                    panel.querySelector(".ai-review-loading").classList.add("d-none");
                    panel.querySelector(".ai-review-empty").classList.add("d-none");
                    const content = panel.querySelector(".ai-review-content");
                    content.innerHTML = html;
                    content.classList.remove("d-none");
                })
                .catch(err => {
                    console.error("Failed to load AI review:", err);
                    panel.querySelector(".ai-review-loading").classList.add("d-none");
                    panel.querySelector(".ai-review-empty").classList.remove("d-none");
                });
        });

        connection.on("ArrivalAiFailed", function (payload) {
            if (window.UserRole !== "Doctor") return;

            const panel = document.querySelector('[data-patient-id="' + payload.patientId + '"] .ai-review-panel');
            if (!panel) return;

            panel.querySelector(".ai-review-loading").classList.add("d-none");
            panel.querySelector(".ai-review-content").classList.add("d-none");
            panel.querySelector(".ai-review-empty").classList.remove("d-none");
        });

        connection.onreconnecting(function () {
            if (window.updateSignalRStatus) window.updateSignalRStatus('reconnecting');
        });

        connection.onreconnected(function () {
            if (window.updateSignalRStatus) window.updateSignalRStatus('connected');
            // Must rejoin SignalR groups after reconnect because server drops group membership with old connectionId
            joinDoctorGroup().then(function () {
                if (typeof window.refreshQueueState === "function") {
                    window.refreshQueueState();
                }
            });
        });

        connection.onclose(function () {
            if (window.updateSignalRStatus) window.updateSignalRStatus('disconnected');
        });

        connection.start().then(function () {
            if (window.updateSignalRStatus) window.updateSignalRStatus('connected');
            joinDoctorGroup();
        }).catch(function (err) {
            console.error("SignalR Connection Error: ", err.toString());
            if (window.updateSignalRStatus) window.updateSignalRStatus('disconnected');
        });
    }
});
