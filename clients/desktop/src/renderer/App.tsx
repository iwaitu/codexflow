import React, { useEffect, useMemo, useRef, useState } from 'react';
import { useQueries, useQuery, useQueryClient } from '@tanstack/react-query';
import { ListTodo, PanelRightClose, PanelRightOpen } from 'lucide-react';
import { BusinessSkillsHub } from './components/business-skills/BusinessSkillsHub';
import { AboutModal } from './components/AboutModal';
import { ChatView } from './components/ChatView';
import { CommandPaletteModal, type CommandPaletteItem } from './components/CommandPaletteModal';
import { Composer, type WorkspaceAttachmentRequest } from './components/Composer';
import { ComposerModelPicker } from './components/ComposerModelPicker';
import { ConversationOverview } from './components/ConversationOverview';
import { PlanApprovalCard, planApprovalIdentity } from './components/PlanApprovalCard';
import { SettingsModal, type SettingsTabKind } from './components/SettingsModal';
import { Sidebar } from './components/Sidebar';
import { StatusBar } from './components/StatusBar';
import { UpdateModal } from './components/UpdateModal';
import { WelcomeWizardModal } from './components/WelcomeWizardModal';
import { WorkspaceInspector } from './components/WorkspaceInspector';
import { isLocalBackendConnection, type AppUpdateState, type OpenLocalWorkspacePayload } from '@shared/ipc';
import { ApiError, apiClient, type ConversationSummary } from './lib/apiClient';
import { toChatMessages } from './lib/sessionRecovery';
import {
  formatOptimisticMessageWithAttachments,
  type ChatAttachment,
  type PendingAttachment,
} from './lib/attachments';
import { useI18n } from './lib/i18n';
import { SessionSseClient } from './lib/sseClient';
import { useAppStore, type InspectorTab } from './stores/useAppStore';
import { usePreferencesStore } from './stores/usePreferencesStore';

export const App: React.FC = () => {
  const queryClient = useQueryClient();
  const { t } = useI18n();
  const { toggleTheme, toggleLanguage, syncHostPreferences } = usePreferencesStore();
  const [workspaceError, setWorkspaceError] = useState<string | null>(null);
  const [bootstrapState, setBootstrapState] = useState<'idle' | 'loading' | 'error'>('idle');
  const [bootstrapError, setBootstrapError] = useState<string | null>(null);
  const [retryBootstrapTick, setRetryBootstrapTick] = useState(0);
  const [cancellingTurn, setCancellingTurn] = useState(false);
  const [creatingConversation, setCreatingConversation] = useState(false);
  const [primaryView, setPrimaryView] = useState<'chat' | 'business-skills'>('chat');
  const [requestedTerminalWorkspace, setRequestedTerminalWorkspace] = useState<string | null>(null);
  const [businessHubMounted, setBusinessHubMounted] = useState(false);
  const [expandedSessionIds, setExpandedSessionIds] = useState<string[]>([]);
  const [externalAttachment, setExternalAttachment] = useState<WorkspaceAttachmentRequest | null>(null);
  const [isCommandPaletteOpen, setCommandPaletteOpen] = useState(false);
  const [isUpdateModalOpen, setUpdateModalOpen] = useState(false);
  const [appUpdateState, setAppUpdateState] = useState<AppUpdateState | null>(null);
  const [environmentIssueCount, setEnvironmentIssueCount] = useState(0);
  const [isAboutOpen, setAboutOpen] = useState(false);
  const [settingsInitialTab, setSettingsInitialTab] = useState<SettingsTabKind>('execution');
  const [chatSearchOpen, setChatSearchOpen] = useState(false);
  const [chatSearchFocusNonce, setChatSearchFocusNonce] = useState(0);
  const [openExecutionFor, setOpenExecutionFor] = useState<string | null>(null);
  const executionToggleRef = useRef<HTMLButtonElement>(null);
  const executionRailRef = useRef<HTMLDivElement>(null);
  const sseRef = useRef<SessionSseClient | null>(null);
  const prevRestartCount = useRef<number>(0);
  const wasTurnRunningRef = useRef(false);
  const pendingCrossSessionIntentRef = useRef<
    | { sessionId: string; type: 'select'; conversationId: string }
    | { sessionId: string; type: 'create' }
    | null
  >(null);
  const crossSessionHandlersRef = useRef<{
    selectConversation: (conversationId: string, targetSessionId?: string) => Promise<void>;
    createConversation: (targetSessionId?: string) => Promise<void>;
  } | null>(null);

  const {
    connection,
    sseState,
    activeSessionId,
    activeConversationId,
    instanceKey,
    activeWorkMode,
    planModeActive,
    planModeVersion,
    planModeExitRequest,
    latestTitleUpdate,
    messages,
    messagesTruncated,
    streamingContent,
    streamingThinking,
    isThinkingStreaming,
    isTurnRunning,
    turnConversationId,
    turnNotice,
    toolCalls,
    pendingApprovals,
    pendingBusinessApprovals,
    pendingBrowserApprovals,
    pendingComputerApprovals,
    browserState,
    computerState,
    currentPlan,
    jobs,
    verificationReceipts,
    workerBar,
    contextWindow,
    isSettingsOpen,
    isWizardOpen,
    wizardDismissed,
    isInspectorOpen,
    inspectorTab,
    workspaceRevision,
    setConnection,
    setSseState,
    setActiveSession,
    setActiveConversation,
    startNewConversation,
    setTurnNotice,
    setSettingsOpen,
    setWizardOpen,
    setInspectorOpen,
    setInspectorTab,
    openInspectorTab,
    appendOptimisticUserMessage,
    applySseEvent,
    reconcileSession,
    reconcileApprovals,
    removeBusinessApproval,
    removeBrowserApproval,
    removeComputerApproval,
    setBrowserState,
    setComputerState,
    setVerificationReceipt,
    refreshContextWindow,
    refreshJobs,
    setSessionPolicyState,
    dismissPlanModeExitRequest,
  } = useAppStore();

  const viewingTurn = !turnConversationId || turnConversationId === activeConversationId;
  const showJobsTab = activeWorkMode !== 'Daily' || jobs.length > 0 || Boolean(workerBar.message);

  useEffect(() => {
    syncHostPreferences();
  }, [syncHostPreferences]);

  useEffect(() => {
    let cancelled = false;
    const bridge = window.codexflow;
    const syncIssueCount = (items: Array<{ severity: string; status: string }>) => {
      if (cancelled) return;
      const missingRequired = items.filter(
        (item) => item.severity === 'required' && item.status !== 'ready',
      ).length;
      setEnvironmentIssueCount(missingRequired);
    };
    void bridge
      ?.inspectEnvironment?.(false)
      .then((report) => syncIssueCount(report.items))
      .catch(() => undefined);
    const unsubscribe = bridge?.onEnvironmentInstallEvent?.((event) => {
      if (event.report) {
        syncIssueCount(event.report.items);
      }
    });
    return () => {
      cancelled = true;
      unsubscribe?.();
    };
  }, []);

  useEffect(() => {
    let active = true;
    void window.codexflow.getBackendConnection().then((info) => {
      if (active) setConnection(info);
    });
    const unsubscribe = window.codexflow.onBackendConnectionChanged((info) => {
      setConnection(info);
    });
    return () => {
      active = false;
      unsubscribe();
    };
  }, [setConnection]);

  const auth = useMemo(() => {
    if (connection?.status === 'ready' && connection.baseUrl && connection.accessToken) {
      return { baseUrl: connection.baseUrl, accessToken: connection.accessToken };
    }
    return null;
  }, [connection]);

  useEffect(() => {
    void refreshContextWindow();
  }, [auth, activeSessionId, activeConversationId, refreshContextWindow]);

  const prevInstanceKey = useRef<string | null>(null);
  useEffect(() => {
    if (instanceKey && prevInstanceKey.current && instanceKey !== prevInstanceKey.current) {
      queryClient.clear();
    }
    if (instanceKey) {
      prevInstanceKey.current = instanceKey;
    }
  }, [instanceKey, queryClient]);

  const systemStatusQuery = useQuery({
    queryKey: ['system-status', instanceKey, auth?.baseUrl],
    queryFn: () => apiClient.getSystemStatus(auth!),
    enabled: Boolean(auth),
    refetchInterval: 30_000,
  });

  const executionSettingsQuery = useQuery({
    queryKey: ['execution-settings', instanceKey, auth?.baseUrl],
    queryFn: () => apiClient.getExecutionSettings(auth!),
    enabled: Boolean(auth),
  });

  const modelSettingsQuery = useQuery({
    queryKey: ['model-settings', instanceKey, auth?.baseUrl],
    queryFn: () => apiClient.getModelSettings(auth!),
    enabled: Boolean(auth),
    refetchInterval: 15_000,
  });

  const modelCatalogQuery = useQuery({
    queryKey: ['model-catalog', instanceKey, auth?.baseUrl, modelSettingsQuery.data?.authMode],
    queryFn: () => apiClient.getModelCatalog(auth!),
    enabled: Boolean(auth && modelSettingsQuery.data?.model),
    retry: false,
    staleTime: 60_000,
  });

  const catalogUpdatedAt = modelCatalogQuery.dataUpdatedAt;
  useEffect(() => {
    if (!catalogUpdatedAt) return;
    void queryClient.invalidateQueries({ queryKey: ['model-settings'] });
    void refreshContextWindow();
  }, [catalogUpdatedAt, queryClient, refreshContextWindow]);

  const changeComposerModel = async (model: string) => {
    const result = await window.codexflow.updateModelSettings({ model });
    if (!result.ok) throw new Error(result.errorMessage ?? '模型切换失败。');
    await queryClient.invalidateQueries({ queryKey: ['model-settings'] });
    await queryClient.invalidateQueries({ queryKey: ['system-status'] });
    await refreshContextWindow();
  };

  const browserSettingsQuery = useQuery({
    queryKey: ['browser-settings', instanceKey, auth?.baseUrl],
    queryFn: () => apiClient.getBrowserSettings(auth!),
    enabled: Boolean(auth),
  });

  const computerSettingsQuery = useQuery({
    queryKey: ['computer-settings', instanceKey, auth?.baseUrl],
    queryFn: () => apiClient.getComputerSettings(auth!),
    enabled: Boolean(auth),
  });

  const sessionsQuery = useQuery({
    queryKey: ['sessions', instanceKey, auth?.baseUrl],
    queryFn: () => apiClient.listSessions(auth!),
    enabled: Boolean(auth),
  });

  const conversationsQuery = useQuery({
    queryKey: ['conversations', instanceKey, auth?.baseUrl, activeSessionId],
    queryFn: () => apiClient.listConversations(auth!, activeSessionId!),
    enabled: Boolean(auth && activeSessionId),
  });

  useEffect(() => {
    if (!activeSessionId) return;
    setExpandedSessionIds((prev) =>
      prev.includes(activeSessionId) ? prev : [...prev, activeSessionId],
    );
  }, [activeSessionId]);

  const expandedOtherSessionIds = useMemo(
    () => expandedSessionIds.filter((id) => id && id !== activeSessionId),
    [expandedSessionIds, activeSessionId],
  );

  const expandedOtherConversationQueries = useQueries({
    queries: expandedOtherSessionIds.map((sid) => ({
      queryKey: ['conversations', instanceKey, auth?.baseUrl, sid],
      queryFn: () => apiClient.listConversations(auth!, sid),
      enabled: Boolean(auth && sid),
    })),
  });

  const conversationsBySession = useMemo(() => {
    const map: Record<string, ConversationSummary[]> = {};
    if (activeSessionId && conversationsQuery.data?.items) {
      map[activeSessionId] = conversationsQuery.data.items;
    }
    expandedOtherSessionIds.forEach((sid, idx) => {
      const items = expandedOtherConversationQueries[idx]?.data?.items;
      if (items) {
        map[sid] = items;
      }
    });
    return map;
  }, [
    activeSessionId,
    conversationsQuery.data?.items,
    expandedOtherSessionIds,
    expandedOtherConversationQueries,
  ]);

  const changesQuery = useQuery({
    queryKey: ['workspace-changes', instanceKey, auth?.baseUrl, activeSessionId, workspaceRevision],
    queryFn: () => apiClient.getChanges(auth!, activeSessionId!),
    enabled: Boolean(auth && activeSessionId && activeWorkMode !== 'Daily'),
  });

  useEffect(() => {
    if (
      activeWorkMode === 'Daily' &&
      inspectorTab !== 'files' &&
      inspectorTab !== 'browser' &&
      inspectorTab !== 'computer' &&
      !(inspectorTab === 'jobs' && showJobsTab)
    ) {
      setInspectorTab('files');
    }
  }, [activeWorkMode, inspectorTab, showJobsTab, setInspectorTab]);

  useEffect(() => {
    if (systemStatusQuery.data && !systemStatusQuery.data.modelConfigured && !wizardDismissed) {
      setWizardOpen(true);
    }
  }, [systemStatusQuery.data, wizardDismissed, setWizardOpen]);

  // Bootstrap default workspace session once backend is ready
  useEffect(() => {
    if (!auth || activeSessionId) {
      setBootstrapState('idle');
      setBootstrapError(null);
      return;
    }
    let cancelled = false;
    setBootstrapState('loading');
    setBootstrapError(null);
    void apiClient
      .bootstrapSession(auth)
      .then((res) => {
        if (!cancelled) {
          setBootstrapState('idle');
          setActiveSession(res.sessionId);
          setSessionPolicyState({
            workMode: res.workMode === 'Daily' ? 'Daily' : 'Development',
            modeVersion: Number(res.modeVersion ?? 1),
            planModeActive: Boolean(res.planModeActive),
            planModeVersion: Number(res.planModeVersion ?? 1),
          });
          void queryClient.invalidateQueries({ queryKey: ['sessions'] });
        }
      })
      .catch((error) => {
        if (!cancelled) {
          setBootstrapState('error');
          setBootstrapError(error instanceof Error ? error.message : String(error));
        }
      });
    return () => {
      cancelled = true;
    };
  }, [auth, activeSessionId, retryBootstrapTick, setActiveSession, setSessionPolicyState, queryClient]);

  // Reconcile snapshot on initial session load or backend restart
  useEffect(() => {
    if (!auth || !activeSessionId) return;
    const currentRestart = connection?.restartCount ?? 0;
    const restarted = currentRestart !== prevRestartCount.current;
    prevRestartCount.current = currentRestart;

    void reconcileSession(restarted ? 'backend_restarted' : 'session_selected', {
      onCursorSynced: (eid, epoch) => sseRef.current?.updateCursor(eid, epoch),
    }).then(() => {
      const intent = pendingCrossSessionIntentRef.current;
      if (!intent || intent.sessionId !== activeSessionId) {
        return;
      }
      if (useAppStore.getState().activeSessionId !== activeSessionId) {
        return;
      }
      pendingCrossSessionIntentRef.current = null;
      if (intent.type === 'select') {
        void crossSessionHandlersRef.current?.selectConversation(
          intent.conversationId,
          intent.sessionId,
        );
      } else {
        void crossSessionHandlersRef.current?.createConversation(intent.sessionId);
      }
    });
  }, [auth, activeSessionId, connection?.restartCount, reconcileSession]);

  // Manage active SSE subscription per session
  useEffect(() => {
    sseRef.current?.stop();
    sseRef.current = null;

    if (!auth || !activeSessionId) {
      setSseState('closed');
      return;
    }

    const state = useAppStore.getState();
    const client = new SessionSseClient({
      baseUrl: auth.baseUrl,
      accessToken: auth.accessToken,
      sessionId: activeSessionId,
      initialLastEventId: state.asOfEventId,
      initialEpoch: state.channelEpoch,
      onEvent: (evt, meta) => applySseEvent(evt, meta),
      onReconcileRequired: (reason, info) => {
        void reconcileSession(reason, {
          expectedEpoch: info?.epoch,
          onCursorSynced: (eid, epoch) => client.updateCursor(eid, epoch),
        });
      },
      onConnectionStateChange: (s) => setSseState(s),
    });
    sseRef.current = client;
    client.start();

    return () => {
      client.stop();
      if (sseRef.current === client) {
        sseRef.current = null;
      }
    };
  }, [auth, activeSessionId, applySseEvent, reconcileSession, setSseState]);

  // 实时响应后端 updateconversationtitle SSE 事件，秒级刷新侧栏标题
  useEffect(() => {
    if (!auth || !latestTitleUpdate) return;
    const targetSessionId = latestTitleUpdate.sessionId ?? activeSessionId;
    if (!targetSessionId) return;

    const queryKey = ['conversations', instanceKey, auth.baseUrl, targetSessionId] as const;
    queryClient.setQueryData<{ items: ConversationSummary[]; total: number; page: number; pageSize: number } | undefined>(
      queryKey,
      (prev) => {
        if (!prev) return prev;
        let touched = false;
        const items = prev.items.map((item) => {
          if (item.conversationId === latestTitleUpdate.conversationId) {
            touched = true;
            return { ...item, name: latestTitleUpdate.title, updatedAtUtc: new Date().toISOString() };
          }
          return item;
        });
        return touched ? { ...prev, items } : prev;
      },
    );
    void queryClient.invalidateQueries({ queryKey });
  }, [auth, instanceKey, activeSessionId, latestTitleUpdate, queryClient]);

  // 绑定新会话 ID 或回合结束后刷新一次会话列表，确保新创建的线程与排序同步
  useEffect(() => {
    const turnFinished = wasTurnRunningRef.current && !isTurnRunning;
    wasTurnRunningRef.current = isTurnRunning;

    if (!auth || !activeSessionId) return;
    if (turnFinished || activeConversationId) {
      void queryClient.invalidateQueries({ queryKey: ['conversations', instanceKey, auth.baseUrl, activeSessionId] });
    }
  }, [auth, instanceKey, activeSessionId, activeConversationId, isTurnRunning, queryClient]);

  const refreshMetadata = () => {
    void queryClient.invalidateQueries({ queryKey: ['model-catalog'] });
    void queryClient.invalidateQueries({ queryKey: ['system-status'] });
    void queryClient.invalidateQueries({ queryKey: ['execution-settings'] });
    void queryClient.invalidateQueries({ queryKey: ['model-settings'] });
    void queryClient.invalidateQueries({ queryKey: ['browser-settings'] });
    void queryClient.invalidateQueries({ queryKey: ['computer-settings'] });
    void queryClient.invalidateQueries({ queryKey: ['sessions'] });
    void refreshContextWindow();
  };

  const activeWorkspaceSession = useMemo(() => {
    if (!activeSessionId || !sessionsQuery.data?.items) return null;
    return sessionsQuery.data.items.find((s) => s.sessionId === activeSessionId) ?? null;
  }, [activeSessionId, sessionsQuery.data]);

  const activeConversation = useMemo(() => {
    if (!activeConversationId || !activeSessionId) return null;
    const list = conversationsBySession[activeSessionId] ?? conversationsQuery.data?.items ?? [];
    return list.find((c) => c.conversationId === activeConversationId) ?? null;
  }, [activeConversationId, activeSessionId, conversationsBySession, conversationsQuery.data]);

  const activeWorkspacePath = activeWorkspaceSession?.workspacePath ?? null;
  const terminalWorkspacePath = isLocalBackendConnection(connection) ? activeWorkspacePath : null;
  const terminalWorkspace = terminalWorkspacePath && activeSessionId
    ? JSON.stringify([instanceKey, activeSessionId, terminalWorkspacePath])
    : null;

  useEffect(() => {
    setRequestedTerminalWorkspace((current) => current === terminalWorkspace ? current : null);
  }, [terminalWorkspace]);

  const openWorkspaceInspectorTab = (tab: InspectorTab) => {
    if (tab === 'terminal') setRequestedTerminalWorkspace(terminalWorkspace);
    openInspectorTab(tab);
  };

  const browserRunning = browserState?.status === 'running';
  const computerActive = Boolean(computerState?.active && !computerState.emergencyStopped);
  const executionPlan = activeSessionId && activeWorkMode !== 'Daily' ? currentPlan : null;
  const [approvalPromptTarget, setApprovalPromptTarget] = useState<HTMLDivElement | null>(null);
  const [dismissedPlanPrompts, setDismissedPlanPrompts] = useState(() => new Set<string>());
  const approvalPromptKey = executionPlan?.status === 'ReadyForApproval'
    ? JSON.stringify([instanceKey, activeSessionId, planApprovalIdentity(executionPlan)])
    : null;
  const showOverview = !isInspectorOpen;
  const hasConversationSidebar = showOverview || Boolean(executionPlan);
  const executionScope = JSON.stringify([activeSessionId, activeConversationId]);
  const executionOpen = Boolean(executionPlan) && openExecutionFor === executionScope;
  const executionLabel = t('overview.executionPlan');
  const executionBackend = systemStatusQuery.data?.executionBackend ?? executionSettingsQuery.data?.backend ?? null;

  useEffect(() => {
    if (executionOpen && executionToggleRef.current?.getClientRects().length) {
      executionRailRef.current?.focus({ preventScroll: true });
    }
  }, [executionOpen]);

  const inspectorToggleLabel = t(isInspectorOpen ? 'workspace.hideInspector' : 'workspace.showInspector');
  const activeToolStatus = [
    browserRunning ? t('overview.browserRunning') : '',
    computerActive ? t('overview.computerActive') : '',
  ].filter(Boolean).join(' · ');
  const overview = {
    conversation: activeConversation,
    hasConversation: Boolean(activeConversationId),
    workspaceName: activeWorkspaceSession?.name ?? null,
    workMode: activeWorkMode,
    planModeActive,
    contextWindow,
    changedFileCount: changesQuery.data?.hasGitRepository ? changesQuery.data.files.length : null,
    jobCount: showJobsTab ? jobs.length : null,
    activeInspectorTab: isInspectorOpen ? inspectorTab : null,
    browserRunning,
    computerActive,
    terminalAvailable: Boolean(terminalWorkspace),
    onOpenInspector: openWorkspaceInspectorTab,
  };

  const toggleInspectorTab = (tab: InspectorTab) => {
    if (isInspectorOpen && inspectorTab === tab) {
      setInspectorOpen(false);
    } else {
      openWorkspaceInspectorTab(tab);
    }
  };

  const handleSend = async (text: string, pendingAttachments: PendingAttachment[] = []) => {
    if (!auth || !activeSessionId) return;
    setTurnNotice(null);

    const resolvedAttachments: ChatAttachment[] = [];
    for (const item of pendingAttachments) {
      if (item.workspaceRelativePath) {
        resolvedAttachments.push({
          name: item.name,
          relativePath: item.workspaceRelativePath,
          sizeBytes: item.sizeBytes,
          contentType: item.contentType,
          isWorkspaceReference: true,
        });
      } else {
        const uploaded = await apiClient.uploadAttachment(auth, activeSessionId, item.file);
        resolvedAttachments.push({
          name: uploaded.name,
          relativePath: uploaded.relativePath,
          sizeBytes: uploaded.sizeBytes,
          contentType: uploaded.contentType,
          isWorkspaceReference: false,
        });
      }
    }

    appendOptimisticUserMessage(formatOptimisticMessageWithAttachments(text, resolvedAttachments));
    try {
      await apiClient.sendChat(auth, {
        sessionId: activeSessionId,
        message: text,
        conversationId: activeConversationId ?? undefined,
        conversationMode: activeConversationId ? 'continue-current' : 'reuse-master',
        attachments: resolvedAttachments.length > 0 ? resolvedAttachments : undefined,
      });
      void queryClient.invalidateQueries({ queryKey: ['conversations', instanceKey, auth.baseUrl, activeSessionId] });
    } catch (error) {
      if (error instanceof ApiError && error.status === 409) {
        setTurnNotice(`当前会话正在执行中，请等待或点击“停止”后重试 (${error.message})`);
      } else {
        setTurnNotice(error instanceof Error ? error.message : String(error));
      }
      await reconcileSession('send_failed', {
        onCursorSynced: (eid, epoch) => sseRef.current?.updateCursor(eid, epoch),
      });
      throw error;
    }
  };

  const handleCancel = async () => {
    if (!auth || !activeSessionId || cancellingTurn) return;
    setCancellingTurn(true);
    try {
      await apiClient.cancelTurn(auth, activeSessionId);
    } catch (error) {
      setTurnNotice(`停止请求失败：${error instanceof Error ? error.message : String(error)}`);
    } finally {
      setCancellingTurn(false);
    }
  };

  const hostAvoidedRef = useRef(false);

  const handleEmergencyStopComputer = async (reason = 'user_emergency_stop') => {
    const bridge = window.codexflow;
    if (!bridge?.emergencyStopComputer) return;
    hostAvoidedRef.current = false;
    try {
      await bridge.emergencyStopComputer({
        sessionId: activeSessionId ?? undefined,
        reason,
      });
      if (auth && activeSessionId) {
        const fresh = await apiClient.getComputerState(auth, activeSessionId).catch(() => null);
        if (fresh) {
          setComputerState(fresh);
        }
      }
    } catch {
      // ignore emergency stop errors during cancellation
    }
  };

  useEffect(() => {
    const bridge = window.codexflow;
    if (!bridge?.avoidHostWindowForComputer || !bridge?.restoreHostWindowForComputer) return;
    const needsAttention =
      pendingComputerApprovals.length > 0 ||
      Boolean(computerState?.takeoverPending) ||
      Boolean(computerState?.emergencyStopped);
    const shouldAvoid =
      !needsAttention &&
      Boolean(computerState?.active && computerState.hostWindowAvoidanceRequested);

    if (shouldAvoid) {
      if (!hostAvoidedRef.current) {
        hostAvoidedRef.current = true;
        void bridge.avoidHostWindowForComputer();
      }
    } else if (hostAvoidedRef.current || (Boolean(computerState?.active) && needsAttention)) {
      hostAvoidedRef.current = false;
      void bridge.restoreHostWindowForComputer();
    }
  }, [
    pendingComputerApprovals.length,
    computerState?.active,
    computerState?.hostWindowAvoidanceRequested,
    computerState?.takeoverPending,
    computerState?.emergencyStopped,
  ]);

  useEffect(() => {
    const bridge = window.codexflow;
    if (!bridge?.setComputerControlActive) return;
    const isActiveControl = Boolean(
      activeSessionId && computerState?.active && !computerState.emergencyStopped,
    );
    void bridge.setComputerControlActive({
      active: isActiveControl,
      sessionId: activeSessionId,
      status: computerState?.status ?? null,
      summary:
        computerState?.lastActionSummary ??
        (computerState?.pinnedProcessName ? `正在操作 ${computerState.pinnedProcessName}` : null),
      shortcut: computerSettingsQuery.data?.emergencyStopShortcut ?? 'CommandOrControl+.',
      hostWindowMinimized: hostAvoidedRef.current,
    });
  }, [
    activeSessionId,
    computerState?.active,
    computerState?.emergencyStopped,
    computerState?.status,
    computerState?.lastActionSummary,
    computerState?.pinnedProcessName,
    computerSettingsQuery.data?.emergencyStopShortcut,
  ]);

  useEffect(() => {
    return () => {
      void window.codexflow?.setComputerControlActive?.({ active: false, sessionId: null });
    };
  }, []);

  useEffect(() => {
    const bridge = window.codexflow;
    if (!bridge?.onComputerEmergencyStopped) return;
    return bridge.onComputerEmergencyStopped((evt) => {
      hostAvoidedRef.current = false;
      const curState = useAppStore.getState();
      const sid = evt.sessionId ?? curState.activeSessionId;
      setTurnNotice('已触发桌面操控紧急停止，所有桌面键鼠注入已中止。');
      if (curState.isTurnRunning && auth && sid) {
        void apiClient.cancelTurn(auth, sid).catch(() => undefined);
      }
      if (auth && sid && sid === curState.activeSessionId) {
        void apiClient
          .getComputerState(auth, sid)
          .then((fresh) => setComputerState(fresh))
          .catch(() => undefined);
      }
    });
  }, [auth, setComputerState, setTurnNotice]);

  const handleCreateSession = async (
    workMode: 'daily' | 'development' = 'daily',
    summary?: string,
  ) => {
    if (!auth) {
      const msg = '后端服务尚未就绪，无法创建新会话。';
      setWorkspaceError(msg);
      setTurnNotice(msg);
      return;
    }
    setWorkspaceError(null);
    try {
      const labelPrefix = workMode === 'daily' ? '日常对话' : '开发工作区';
      const created = await apiClient.createSession(
        auth,
        `${labelPrefix} ${new Date().toLocaleTimeString()}`,
        workMode,
      );
      const nextWorkMode = created.workMode === 'Daily' ? 'Daily' : workMode === 'daily' ? 'Daily' : 'Development';
      setPrimaryView('chat');
      setActiveSession(created.sessionId);
      setSessionPolicyState({
        workMode: nextWorkMode,
        modeVersion: Number(created.modeVersion ?? 1),
        planModeActive: Boolean(created.planModeActive),
        planModeVersion: Number(created.planModeVersion ?? 1),
      });
      setTurnNotice(
        summary
          ? `已创建新 ${nextWorkMode === 'Daily' ? '日常模式' : '开发模式'} 会话，摘要参考：${summary}`
          : `已新建并切换到 ${nextWorkMode === 'Daily' ? '日常模式' : '开发模式'} 会话。`,
      );
      void queryClient.invalidateQueries({ queryKey: ['sessions'] });
    } catch (error) {
      const msg = error instanceof Error ? error.message : String(error);
      setWorkspaceError(`新建会话失败：${msg}`);
      setTurnNotice(`新建会话失败：${msg}`);
    }
  };

  const handleOpenDailyAssistant = async () => {
    if (!auth) {
      const msg = '后端服务尚未就绪，无法打开日常助手。';
      setWorkspaceError(msg);
      setTurnNotice(msg);
      return;
    }
    setWorkspaceError(null);
    try {
      const res = await apiClient.getOrCreateDailyAssistant(auth);
      const nextWorkMode = res.workMode === 'Daily' ? 'Daily' : 'Development';
      const isSameSession = res.sessionId === useAppStore.getState().activeSessionId;
      setPrimaryView('chat');
      if (!isSameSession) {
        setActiveSession(res.sessionId);
      }
      setSessionPolicyState({
        workMode: nextWorkMode,
        modeVersion: Number(res.modeVersion ?? 1),
        planModeActive: Boolean(res.planModeActive),
        planModeVersion: Number(res.planModeVersion ?? 1),
      });
      setTurnNotice(
        isSameSession
          ? '当前已在「日常助手」（日常模式）工作空间。'
          : '已切换到「日常助手」（日常模式）：支持文档整理与受控 Shell 审批。',
      );
      void queryClient.invalidateQueries({ queryKey: ['sessions'] });
    } catch (error) {
      const msg = error instanceof Error ? error.message : String(error);
      setWorkspaceError(`打开日常助手失败：${msg}`);
      setTurnNotice(`打开日常助手失败：${msg}`);
    }
  };

  const handleEnterPlanMode = async () => {
    if (!auth || !activeSessionId) return;
    try {
      const res = await apiClient.enterPlanMode(auth, activeSessionId, 'user_slash_command');
      setSessionPolicyState({
        workMode: res.workMode === 'Daily' ? 'Daily' : 'Development',
        modeVersion: Number(res.modeVersion ?? 1),
        planModeActive: res.planModeActive,
        planModeVersion: Number(res.planModeVersion ?? 1),
      });
      setTurnNotice('已进入只读 Plan Mode（输入 /plan off 可退出）。');
    } catch (error) {
      const msg = error instanceof Error ? error.message : String(error);
      setTurnNotice(`进入 Plan Mode 失败：${msg}`);
    }
  };

  const handleExitPlanMode = async (expectedPlan?: string): Promise<string | null> => {
    if (!activeSessionId) return '请先选择会话。';
    const { sessionGeneration, connectionGeneration } = useAppStore.getState();
    const isCurrent = () => {
      const state = useAppStore.getState();
      return state.sessionGeneration === sessionGeneration && state.connectionGeneration === connectionGeneration &&
        state.activeSessionId === activeSessionId && state.activeConversationId === activeConversationId;
    };
    const sessionChanged = '会话已切换，请在当前会话重试。';
    let failure: string;
    try {
      const res = await window.codexflow.setSessionPlanMode({
        sessionId: activeSessionId,
        active: false,
        expectedPlanModeVersion: planModeVersion,
        reason: 'user_confirmed_exit',
      });
      if (!isCurrent()) return sessionChanged;
      if (res.ok && res.data?.planModeActive === false) {
        setSessionPolicyState({
          workMode: res.data.workMode === 'Daily' ? 'Daily' : 'Development',
          modeVersion: Number(res.data.modeVersion ?? 1),
          planModeActive: false,
          planModeVersion: Number(res.data.planModeVersion ?? 1),
        });
        const current = useAppStore.getState().currentPlan;
        if (expectedPlan && (!current || planApprovalIdentity(current) !== expectedPlan)) {
          return '计划已更新，请核对最新文件范围后重新批准。';
        }
        setTurnNotice('已退出 Plan Mode，工具权限已恢复。');
        return null;
      }
      failure = res.status === 409 ? 'Plan Mode 版本状态已变更，请核对当前状态后重试。'
        : res.errorMessage || `无法确认已退出 Plan Mode (${res.status})`;
    } catch (err) {
      failure = err instanceof Error ? err.message : String(err);
    }
    if (!isCurrent()) return sessionChanged;
    await reconcileSession('plan_mode_exit_failed', {
      onCursorSynced: (eid, epoch) => sseRef.current?.updateCursor(eid, epoch),
    });
    if (!isCurrent()) return sessionChanged;
    setTurnNotice(failure);
    return failure;
  };

  const handleCompactContext = async (focus?: string) => {
    if (!auth || !activeSessionId) {
      setTurnNotice('当前没有活动会话，无法压缩上下文。');
      return;
    }
    if (isTurnRunning) {
      setTurnNotice('当前回合正在执行中，请等待完成或取消后再压缩上下文。');
      return;
    }
    const { sessionGeneration, connectionGeneration } = useAppStore.getState();
    const isSameWorkspace = () => {
      const latest = useAppStore.getState();
      return latest.sessionGeneration === sessionGeneration && latest.connectionGeneration === connectionGeneration;
    };
    setTurnNotice('正在压缩当前会话上下文，请稍候…');
    try {
      const res = await apiClient.compactContext(auth, activeSessionId, {
        conversationId: activeConversationId ?? undefined,
        focus: focus?.trim() || undefined,
      });
      if (!isSameWorkspace()) return;
      void refreshContextWindow();
      if (useAppStore.getState().activeConversationId !== activeConversationId) return;
      if (res.compressed) {
        setTurnNotice(
          `上下文已压缩：归档 ${res.compressedTurnCount} 条对话，估算占用 ${res.estimatedTokensBefore.toLocaleString()} → ${res.estimatedTokensAfter.toLocaleString()} tokens。`,
        );
      } else {
        setTurnNotice('当前没有可压缩的新增对话上下文。');
      }
    } catch (error) {
      if (!isSameWorkspace() || useAppStore.getState().activeConversationId !== activeConversationId) return;
      const msg = error instanceof Error ? error.message : String(error);
      setTurnNotice(`压缩上下文失败：${msg}`);
    }
  };

  const handleSlashCommand = async (action: {
    kind: 'plan-on' | 'plan-off' | 'compact' | 'daily' | 'dev';
    argument?: string;
  }) => {
    if (action.kind === 'plan-on') {
      await handleEnterPlanMode();
      return;
    }
    if (action.kind === 'plan-off') {
      await handleExitPlanMode();
      return;
    }
    if (action.kind === 'compact') {
      await handleCompactContext(action.argument);
      return;
    }
    if (action.kind === 'daily') {
      await handleCreateSession('daily', action.argument);
      return;
    }
    await handleCreateSession('development', action.argument);
  };

  const handleCreateConversation = async (targetSessionId?: string) => {
    if (!auth || isTurnRunning || creatingConversation) return;
    const sid = targetSessionId ?? activeSessionId;
    if (!sid) return;
    setPrimaryView('chat');
    if (sid !== activeSessionId) {
      pendingCrossSessionIntentRef.current = { sessionId: sid, type: 'create' };
      setActiveSession(sid);
      return;
    }
    setWorkspaceError(null);
    setCreatingConversation(true);
    try {
      const created = await apiClient.createConversation(auth, sid);
      startNewConversation(created.conversationId);
      const queryKey = ['conversations', instanceKey, auth.baseUrl, sid] as const;
      queryClient.setQueryData<{ items: ConversationSummary[]; total: number; page: number; pageSize: number } | undefined>(
        queryKey,
        (prev) => {
          if (!prev) {
            return { items: [created], total: 1, page: 1, pageSize: 50 };
          }
          const exists = prev.items.some((item) => item.conversationId === created.conversationId);
          const remaining = prev.items.filter((item) => item.conversationId !== created.conversationId);
          return {
            ...prev,
            items: [created, ...remaining],
            total: exists ? prev.total : prev.total + 1,
          };
        },
      );
      void queryClient.invalidateQueries({ queryKey });
    } catch (error) {
      setWorkspaceError(error instanceof Error ? error.message : String(error));
    } finally {
      setCreatingConversation(false);
    }
  };

  const openWorkspace = async (request: OpenLocalWorkspacePayload) => {
    const res = await window.codexflow.openLocalWorkspace(request);
    if (!res.ok || !res.data) {
      throw new Error(res.errorMessage || `无法打开工作区 (${res.status})`);
    }
    setPrimaryView('chat');
    setActiveSession(res.data.sessionId);
    void queryClient.invalidateQueries({ queryKey: ['sessions'] });
  };

  const handleOpenFolder = async (workMode?: 'Daily') => {
    setWorkspaceError(null);
    try {
      const folder = await window.codexflow.pickFolder();
      if (folder) await openWorkspace({ path: folder, workMode });
    } catch (error) {
      setWorkspaceError(error instanceof Error ? error.message : String(error));
    }
  };

  const handleSelectConversation = async (conversationId: string, targetSessionId?: string) => {
    if (!auth) return;
    const sid = targetSessionId ?? activeSessionId;
    if (!sid) return;
    setPrimaryView('chat');
    if (sid !== activeSessionId) {
      pendingCrossSessionIntentRef.current = {
        sessionId: sid,
        type: 'select',
        conversationId,
      };
      setActiveSession(sid);
      return;
    }
    const gen = useAppStore.getState().sessionGeneration;
    setActiveConversation(conversationId);
    try {
      const history = await apiClient.getHistory(auth, conversationId);
      const cur = useAppStore.getState();
      if (cur.activeSessionId !== sid || cur.sessionGeneration !== gen || cur.activeConversationId !== conversationId) {
        return;
      }
      useAppStore.setState({ messages: toChatMessages(history), messagesTruncated: false });
    } catch (error) {
      setTurnNotice(`加载历史对话失败：${error instanceof Error ? error.message : String(error)}`);
    }
  };

  crossSessionHandlersRef.current = {
    selectConversation: handleSelectConversation,
    createConversation: handleCreateConversation,
  };

  const handleVerifyJob = async (jobId: string) => {
    if (!auth || !activeSessionId) return;
    const sid = activeSessionId;
    const gen = useAppStore.getState().sessionGeneration;
    try {
      const receipt = await apiClient.verifyArtifact(auth, sid, jobId);
      const cur = useAppStore.getState();
      if (cur.activeSessionId !== sid || cur.sessionGeneration !== gen) {
        return;
      }
      setVerificationReceipt(jobId, receipt);
      await refreshJobs();
    } catch (error) {
      setTurnNotice(`触发验收失败：${error instanceof Error ? error.message : String(error)}`);
    }
  };

  const controlPlaneAvailable =
    connection?.controlPlaneAvailable ?? systemStatusQuery.data?.controlPlaneAvailable ?? true;

  const openSettingsTab = (tab: SettingsTabKind = 'execution') => {
    setSettingsInitialTab(tab);
    setSettingsOpen(true);
  };

  const commandActionsRef = useRef<{
    newConversation: () => void;
    newWorkspace: () => void;
    openFolder: () => void;
    openSettings: (tab?: SettingsTabKind) => void;
    openUpdates: () => void;
    openAbout: () => void;
    openCommandPalette: () => void;
    toggleTheme: () => void;
    toggleInspector: (tab: InspectorTab) => void;
    switchView: (view: 'chat' | 'business-skills') => void;
  } | null>(null);

  commandActionsRef.current = {
    newConversation: () => void handleCreateConversation(),
    newWorkspace: () => void handleCreateSession(),
    openFolder: () => void handleOpenFolder(),
    openSettings: (tab = 'execution') => openSettingsTab(tab),
    openUpdates: () => setUpdateModalOpen(true),
    openAbout: () => setAboutOpen(true),
    openCommandPalette: () => setCommandPaletteOpen(true),
    toggleTheme: () => toggleTheme(),
    toggleInspector: (tab) => {
      setPrimaryView('chat');
      toggleInspectorTab(tab);
    },
    switchView: (view) => setPrimaryView(view),
  };

  useEffect(() => {
    let active = true;
    const bridge = window.codexflow;
    void bridge?.getUpdateState?.().then((state) => {
      if (active && state) {
        setAppUpdateState(state);
      }
    });
    const unsubscribe = bridge?.onUpdateStateChanged?.((state) => {
      if (active) {
        setAppUpdateState(state);
      }
    });
    return () => {
      active = false;
      unsubscribe?.();
    };
  }, []);

  useEffect(() => {
    const unsubscribe = window.codexflow?.onCommandAction?.((action) => {
      const actions = commandActionsRef.current;
      if (!actions) return;
      switch (action) {
        case 'new-conversation':
          actions.newConversation();
          return;
        case 'new-workspace':
          actions.newWorkspace();
          return;
        case 'open-folder':
          actions.openFolder();
          return;
        case 'open-settings':
          actions.openSettings('execution');
          return;
        case 'open-environment':
          actions.openSettings('environment');
          return;
        case 'open-updates':
          actions.openUpdates();
          return;
        case 'open-about':
          actions.openAbout();
          return;
        case 'open-command-palette':
          actions.openCommandPalette();
          return;
        case 'toggle-theme':
          actions.toggleTheme();
          return;
        case 'toggle-inspector-files':
          actions.toggleInspector('files');
          return;
        case 'toggle-inspector-changes':
          actions.toggleInspector('changes');
          return;
        case 'toggle-inspector-jobs':
          actions.toggleInspector('jobs');
          return;
        case 'switch-view-chat':
          actions.switchView('chat');
          return;
        case 'switch-view-skills':
          actions.switchView('business-skills');
          return;
      }
    });
    return () => {
      unsubscribe?.();
    };
  }, []);

  useEffect(() => {
    const onKeyDown = (event: KeyboardEvent) => {
      if (event.isComposing || event.keyCode === 229) return;
      const mod = event.ctrlKey || event.metaKey;
      const terminalFocused = event.target instanceof HTMLElement && event.target.closest('[data-workspace-terminal]');

      if (
        isTurnRunning &&
        !event.shiftKey &&
        !event.altKey &&
        ((mod && event.key === '.') ||
          (event.key === 'Escape' &&
            !terminalFocused &&
            !isSettingsOpen &&
            !isCommandPaletteOpen &&
            !isAboutOpen &&
            !isUpdateModalOpen &&
            !chatSearchOpen))
      ) {
        event.preventDefault();
        if (computerState?.active && !computerState.emergencyStopped) {
          void handleEmergencyStopComputer('window_shortcut').finally(() => {
            void handleCancel();
          });
        } else {
          void handleCancel();
        }
        return;
      }

      if (terminalFocused || !mod) return;
      const key = event.key.toLowerCase();
      const actions = commandActionsRef.current;
      if (!actions) return;

      if (key === 'k' && !event.shiftKey && !event.altKey) {
        event.preventDefault();
        setCommandPaletteOpen((prev) => !prev);
        return;
      }
      if (key === 'f' && !event.shiftKey && !event.altKey) {
        if (primaryView === 'chat' && !isSettingsOpen && !isCommandPaletteOpen) {
          event.preventDefault();
          setChatSearchOpen(true);
          setChatSearchFocusNonce((n) => n + 1);
        }
        return;
      }
      if (key === ',' && !event.shiftKey && !event.altKey) {
        event.preventDefault();
        actions.openSettings('execution');
        return;
      }
      if (key === 'n' && !event.shiftKey && !event.altKey) {
        event.preventDefault();
        actions.newConversation();
        return;
      }
      if (key === 'o' && !event.shiftKey && !event.altKey && controlPlaneAvailable) {
        event.preventDefault();
        actions.openFolder();
        return;
      }
      if (event.shiftKey && !event.altKey && activeSessionId) {
        if (key === 'f') {
          event.preventDefault();
          actions.toggleInspector('files');
        } else if (key === 'g') {
          event.preventDefault();
          actions.toggleInspector('changes');
        } else if (key === 'j') {
          event.preventDefault();
          actions.toggleInspector('jobs');
        }
      }
    };
    window.addEventListener('keydown', onKeyDown);
    return () => window.removeEventListener('keydown', onKeyDown);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [
    activeSessionId,
    controlPlaneAvailable,
    primaryView,
    isSettingsOpen,
    isCommandPaletteOpen,
    isAboutOpen,
    isUpdateModalOpen,
    chatSearchOpen,
    isTurnRunning,
    computerState?.active,
    computerState?.emergencyStopped,
  ]);

  const commandPaletteItems = useMemo<CommandPaletteItem[]>(
    () => [
      {
        id: 'search-in-chat',
        group: t('palette.group.workspace'),
        label: '在当前会话中搜索',
        keywords: 'find search ctrl+f 搜索 查找 会话',
        shortcut: 'Ctrl/Cmd+F',
        disabled: !activeSessionId,
        onRun: () => {
          setPrimaryView('chat');
          setChatSearchOpen(true);
          setChatSearchFocusNonce((n) => n + 1);
        },
      },
      {
        id: 'compact-context',
        group: t('palette.group.workspace'),
        label: '压缩当前会话上下文 (/compact)',
        keywords: 'compact compress context 压缩 上下文 摘要',
        disabled: !auth || !activeSessionId || isTurnRunning,
        onRun: () => void handleCompactContext(),
      },
      {
        id: 'new-conversation',
        group: t('palette.group.workspace'),
        label: t('palette.cmd.newConversation'),
        keywords: 'new chat thread 新建对话 会话',
        shortcut: 'Ctrl/Cmd+N',
        disabled: !auth || !activeSessionId || isTurnRunning || creatingConversation,
        onRun: () => void handleCreateConversation(),
      },
      {
        id: 'new-workspace',
        group: t('palette.group.workspace'),
        label: t('palette.cmd.newWorkspace'),
        keywords: 'new session workspace 新建工作区',
        disabled: !auth,
        onRun: () => void handleCreateSession(),
      },
      {
        id: 'open-folder',
        group: t('palette.group.workspace'),
        label: t('palette.cmd.openFolder'),
        keywords: 'open folder directory workspace 打开文件夹 目录',
        shortcut: 'Ctrl/Cmd+O',
        disabled: !controlPlaneAvailable,
        onRun: () => void handleOpenFolder(),
      },
      {
        id: 'view-chat',
        group: t('palette.group.view'),
        label: t('palette.cmd.viewChat'),
        keywords: 'chat view workspace 对话 工作区',
        onRun: () => setPrimaryView('chat'),
      },
      {
        id: 'view-skills',
        group: t('palette.group.view'),
        label: t('palette.cmd.viewSkills'),
        keywords: 'plugins skills hub 插件 技能',
        onRun: () => setPrimaryView('business-skills'),
      },
      {
        id: 'toggle-files',
        group: t('palette.group.view'),
        label: t('palette.cmd.toggleFiles'),
        keywords: 'files tree inspector 文件树',
        shortcut: 'Ctrl/Cmd+Shift+F',
        disabled: !activeSessionId,
        onRun: () => {
          setPrimaryView('chat');
          toggleInspectorTab('files');
        },
      },
      {
        id: 'toggle-changes',
        group: t('palette.group.view'),
        label: t('palette.cmd.toggleChanges'),
        keywords: 'git diff changes 变更 差异',
        shortcut: 'Ctrl/Cmd+Shift+G',
        disabled: !activeSessionId,
        onRun: () => {
          setPrimaryView('chat');
          toggleInspectorTab('changes');
        },
      },
      {
        id: 'toggle-jobs',
        group: t('palette.group.view'),
        label: t('palette.cmd.toggleJobs'),
        keywords: 'background jobs 作业 任务',
        shortcut: 'Ctrl/Cmd+Shift+J',
        disabled: !activeSessionId,
        onRun: () => {
          setPrimaryView('chat');
          toggleInspectorTab('jobs');
        },
      },
      {
        id: 'toggle-theme',
        group: t('palette.group.preferences'),
        label: t('palette.cmd.toggleTheme'),
        keywords: 'theme dark light 主题 深色 浅色',
        onRun: () => toggleTheme(),
      },
      {
        id: 'toggle-language',
        group: t('palette.group.preferences'),
        label: t('palette.cmd.toggleLanguage'),
        keywords: 'language i18n chinese english 语言 中文 英文',
        onRun: () => toggleLanguage(),
      },
      {
        id: 'open-settings',
        group: t('palette.group.system'),
        label: t('palette.cmd.openSettings'),
        keywords: 'settings preferences 设置 配置',
        shortcut: 'Ctrl/Cmd+,',
        onRun: () => openSettingsTab('execution'),
      },
      {
        id: 'open-environment',
        group: t('palette.group.system'),
        label: t('env.title'),
        keywords: 'environment dependencies doctor install dotnet git node python docker 环境 依赖 检测 安装',
        onRun: () => openSettingsTab('environment'),
      },
      {
        id: 'check-updates',
        group: t('palette.group.system'),
        label: t('palette.cmd.checkUpdates'),
        keywords: 'update version release 检查更新 版本',
        onRun: () => setUpdateModalOpen(true),
      },
      {
        id: 'restart-backend',
        group: t('palette.group.system'),
        label: t('palette.cmd.restartBackend'),
        keywords: 'restart host backend 重启后端',
        disabled: connection?.mode !== 'managed',
        onRun: () => void window.codexflow.restartBackend(),
      },
      {
        id: 'about',
        group: t('palette.group.system'),
        label: t('palette.cmd.about'),
        keywords: 'about version author github 关于 版本 作者 项目地址',
        onRun: () => setAboutOpen(true),
      },
    ],
    // eslint-disable-next-line react-hooks/exhaustive-deps
    [t, auth, activeSessionId, isTurnRunning, creatingConversation, controlPlaneAvailable, connection?.mode],
  );

  return (
    <div className="flex h-screen w-screen flex-col bg-slate-950 text-slate-100">
      <div className="flex min-h-0 flex-1">
        <Sidebar
          sessions={sessionsQuery.data?.items ?? []}
          conversations={conversationsQuery.data?.items ?? []}
          conversationsBySession={conversationsBySession}
          expandedSessionIds={expandedSessionIds}
          onToggleExpandSession={(sid) =>
            setExpandedSessionIds((prev) =>
              prev.includes(sid) ? prev.filter((id) => id !== sid) : [...prev, sid],
            )
          }
          activeSessionId={activeSessionId}
          activeConversationId={activeConversationId}
          activePrimaryView={primaryView}
          onSelectPrimaryView={(view) => {
            if (view === 'business-skills') setBusinessHubMounted(true);
            setPrimaryView(view);
          }}
          controlPlaneAvailable={controlPlaneAvailable}
          isTurnRunning={isTurnRunning}
          creatingConversation={creatingConversation}
          onSelectSession={(sid) => {
            setPrimaryView('chat');
            setActiveSession(sid);
          }}
          onSelectConversation={(cid, sid) => void handleSelectConversation(cid, sid)}
          onCreateConversation={handleCreateConversation}
          onOpenDailyAssistant={handleOpenDailyAssistant}
          onOpenFolder={handleOpenFolder}
          onOpenDailyFolder={() => handleOpenFolder('Daily')}
          onCloneRepository={(repositoryUrl, path) => openWorkspace({ path, repositoryUrl })}
          onRenameSession={async (sid, name) => {
            if (!auth) return;
            setWorkspaceError(null);
            try {
              await apiClient.updateSession(auth, sid, { name });
              void queryClient.invalidateQueries({ queryKey: ['sessions'] });
            } catch (error) {
              setWorkspaceError(`重命名失败：${error instanceof Error ? error.message : String(error)}`);
              throw error;
            }
          }}
          onArchiveSession={async (sid) => {
            if (!auth) return;
            setWorkspaceError(null);
            try {
              await apiClient.updateSession(auth, sid, { isArchived: true });
              if (activeSessionId === sid) setActiveSession(null);
              void queryClient.invalidateQueries({ queryKey: ['sessions'] });
            } catch (error) {
              setWorkspaceError(`归档失败：${error instanceof Error ? error.message : String(error)}`);
              throw error;
            }
          }}
          onDeleteSession={async (sid) => {
            if (!auth) return;
            setWorkspaceError(null);
            try {
              await apiClient.deleteSession(auth, sid);
              if (activeSessionId === sid) setActiveSession(null);
              void queryClient.invalidateQueries({ queryKey: ['sessions'] });
            } catch (error) {
              setWorkspaceError(`删除失败：${error instanceof Error ? error.message : String(error)}`);
              throw error;
            }
          }}
          onRenameConversation={async (cid, name) => {
            if (!auth) return;
            setWorkspaceError(null);
            try {
              await apiClient.updateConversation(auth, cid, { name });
              void queryClient.invalidateQueries({ queryKey: ['conversations'] });
            } catch (error) {
              setWorkspaceError(`重命名对话失败：${error instanceof Error ? error.message : String(error)}`);
              throw error;
            }
          }}
          onDeleteConversation={async (cid) => {
            if (!auth) return;
            setWorkspaceError(null);
            try {
              await apiClient.deleteConversation(auth, cid);
              if (activeConversationId === cid) setActiveConversation(null);
              void queryClient.invalidateQueries({ queryKey: ['conversations'] });
            } catch (error) {
              setWorkspaceError(`删除对话失败：${error instanceof Error ? error.message : String(error)}`);
              throw error;
            }
          }}
          onOpenSettings={() => openSettingsTab('execution')}
          workspaceError={workspaceError}
        />

        <main className="@container flex min-w-0 flex-1 flex-col bg-slate-900/40">
          {(primaryView === 'business-skills' || businessHubMounted) && (
            <div className={primaryView === 'business-skills' ? 'flex min-h-0 flex-1 flex-col' : 'hidden'}>
              <BusinessSkillsHub
                auth={auth}
                instanceKey={instanceKey}
                activeSessionId={activeSessionId}
                controlPlaneAvailable={controlPlaneAvailable}
                modelConfigured={Boolean(
                  systemStatusQuery.data?.modelConfigured ?? modelSettingsQuery.data?.model,
                )}
              />
            </div>
          )}
          <div className={primaryView === 'business-skills' ? 'hidden' : 'flex min-h-0 flex-1 flex-col'}>
              <div className="flex h-11 shrink-0 items-center justify-between gap-3 border-b border-slate-800/80 bg-slate-950/60 px-4 text-xs">
                <div className="flex min-w-0 items-center gap-2">
                  <span className="truncate font-medium text-slate-200">
                    {activeWorkspaceSession?.name || t('workspace.unselected')}
                  </span>
                  {activeConversation?.name && (
                    <span className="truncate text-slate-400" title={activeConversation.name}>
                      / {activeConversation.name}
                    </span>
                  )}
                  <span
                    className={`shrink-0 rounded px-1.5 py-0.5 text-[10px] font-medium ${
                      activeWorkMode === 'Daily'
                        ? 'bg-emerald-500/15 text-emerald-300'
                        : 'bg-indigo-500/15 text-indigo-300'
                    }`}
                  >
                    {activeWorkMode === 'Daily' ? '日常模式' : '开发模式'}
                  </span>
                  {planModeActive && (
                    <span className="shrink-0 rounded border border-amber-500/40 bg-amber-500/15 px-1.5 py-0.5 text-[10px] font-medium text-amber-200">
                      Plan Mode
                    </span>
                  )}
                  {activeWorkspacePath && !(activeWorkMode === 'Daily' && !activeWorkspaceSession?.isExternalWorkspace) && (
                    <span className="hidden truncate font-mono text-[11px] text-slate-500 @min-[54rem]:inline" title={activeWorkspacePath}>
                      {activeWorkspacePath}
                    </span>
                  )}
                </div>
                <div className="flex shrink-0 items-center gap-2">
                  {executionPlan && (
                    <button
                      ref={executionToggleRef}
                      type="button"
                      className="inline-flex items-center gap-1.5 rounded-md border border-slate-800 bg-slate-900 p-1.5 text-slate-300 hover:bg-slate-800 hover:text-slate-100 aria-expanded:bg-slate-800 @min-[72rem]:hidden"
                      aria-label={executionLabel}
                      title={executionLabel}
                      aria-controls="conversation-sidebar"
                      aria-expanded={executionOpen}
                      onClick={() => setOpenExecutionFor(executionOpen ? null : executionScope)}
                    >
                      <ListTodo className="h-4 w-4" aria-hidden="true" />
                      <span className="hidden @min-[30rem]:inline">{executionLabel}</span>
                    </button>
                  )}
                  <button
                    type="button"
                    onClick={() => setInspectorOpen(!isInspectorOpen)}
                    aria-label={inspectorToggleLabel}
                    aria-expanded={isInspectorOpen}
                    aria-controls={isInspectorOpen ? 'workspace-inspector' : undefined}
                    aria-describedby={activeToolStatus ? 'workspace-control-status' : undefined}
                    title={inspectorToggleLabel}
                    className="inline-flex shrink-0 items-center gap-1.5 rounded-md border border-slate-800 bg-slate-900 p-1.5 text-slate-300 hover:bg-slate-800 hover:text-slate-100"
                  >
                    {isInspectorOpen
                      ? <PanelRightClose className="h-4 w-4" aria-hidden="true" />
                      : <PanelRightOpen className="h-4 w-4" aria-hidden="true" />}
                    {browserRunning && <span className="h-1.5 w-1.5 rounded-full bg-emerald-400" aria-hidden="true" />}
                    {computerActive && <span className="h-1.5 w-1.5 animate-pulse rounded-full bg-rose-400" aria-hidden="true" />}
                  </button>
                </div>
                {activeToolStatus && <span id="workspace-control-status" className="sr-only">{activeToolStatus}</span>}
              </div>

              <div
                data-has-sidebar={hasConversationSidebar || undefined}
                className="conversation-layout relative grid min-h-0 flex-1 grid-rows-[minmax(0,1fr)]"
              >
                <div className="@container flex min-h-0 min-w-0 flex-col">
                  <ChatView
                    sessionId={activeSessionId}
                    conversationId={activeConversationId}
                    messages={messages}
                    messagesTruncated={messagesTruncated}
                    streamingContent={viewingTurn ? streamingContent : ''}
                    streamingThinking={viewingTurn ? streamingThinking : ''}
                    isThinkingStreaming={viewingTurn && isThinkingStreaming}
                    isTurnRunning={viewingTurn && isTurnRunning}
                    toolCalls={viewingTurn ? toolCalls : []}
                    pendingApprovals={pendingApprovals}
                    pendingBusinessApprovals={pendingBusinessApprovals}
                    pendingBrowserApprovals={pendingBrowserApprovals}
                    pendingComputerApprovals={pendingComputerApprovals}
                    hasCurrentPlan={Boolean(currentPlan)}
                    executionPlan={executionPlan}
                    jobs={jobs}
                    controlPlaneAvailable={controlPlaneAvailable}
                    workMode={activeWorkMode}
                    planModeActive={planModeActive}
                    planModeExitRequest={planModeExitRequest}
                    bootstrapState={bootstrapState}
                    bootstrapError={bootstrapError}
                    sseState={sseState}
                    onRetryBootstrap={() => setRetryBootstrapTick((n) => n + 1)}
                    onOpenDailyAssistant={handleOpenDailyAssistant}
                    onCreateDailySession={() => handleCreateSession('daily')}
                    onOpenFolder={handleOpenFolder}
                    onApprovalResolved={() => void reconcileApprovals()}
                    onBusinessApprovalResolved={(approvalId) => removeBusinessApproval(approvalId)}
                    onBrowserApprovalResolved={(approvalId) => removeBrowserApproval(approvalId)}
                    onComputerApprovalResolved={(approvalId) => removeComputerApproval(approvalId)}
                    onConfirmExitPlanMode={async () => { await handleExitPlanMode(); }}
                    onDismissPlanModeExitRequest={dismissPlanModeExitRequest}
                    onSwitchManaged={() => void window.codexflow.switchToManaged()}
                    searchOpen={chatSearchOpen}
                    searchFocusNonce={chatSearchFocusNonce}
                    onCloseSearch={() => setChatSearchOpen(false)}
                  />

                  <div ref={setApprovalPromptTarget} className="chat-gutter shrink-0 empty:hidden" />
                  <Composer
                    disabled={!auth || !activeSessionId}
                    disabledReason={
                      !auth
                        ? '后端服务连接中或未就绪，请等待连接恢复...'
                        : !activeSessionId
                          ? '请先在左侧选择工作区，或点击「日常助手」「打开本地目录」开始对话...'
                          : undefined
                    }
                    isTurnRunning={isTurnRunning}
                    cancelling={cancellingTurn}
                    turnNotice={turnNotice}
                    workspacePath={activeWorkspacePath}
                    supportsMultimodal={Boolean(modelSettingsQuery.data?.supportsMultimodal)}
                    externalAttachment={externalAttachment}
                    workMode={activeWorkMode}
                    planModeActive={planModeActive}
                    controlPlaneAvailable={controlPlaneAvailable}
                    isComputerActive={computerActive}
                    modelPicker={<ComposerModelPicker model={modelSettingsQuery.data?.model}
                      models={modelCatalogQuery.data ?? []} disabled={!auth || !controlPlaneAvailable || isTurnRunning}
                      loading={modelCatalogQuery.isFetching}
                      error={modelCatalogQuery.isError ? '无法获取模型列表，请检查连接后刷新。' : undefined}
                      onChange={changeComposerModel} onRefresh={() => void modelCatalogQuery.refetch()} />}
                    onSend={handleSend}
                    onCancel={handleCancel}
                    onEmergencyStop={() => handleEmergencyStopComputer('composer_shortcut')}
                    onSlashCommand={handleSlashCommand}
                    onOpenDailyAssistant={handleOpenDailyAssistant}
                  />
                </div>
                {primaryView === 'chat' && hasConversationSidebar && (
                  <div
                    ref={executionRailRef}
                    id="conversation-sidebar"
                    tabIndex={-1}
                    data-execution-open={executionOpen || undefined}
                    onKeyDown={(event) => {
                      if (event.key === 'Escape' && executionOpen && executionToggleRef.current?.getClientRects().length) {
                        event.stopPropagation();
                        setOpenExecutionFor(null);
                        executionToggleRef.current.focus();
                      }
                    }}
                    className="conversation-sidebar min-h-0 min-w-0 flex-col gap-4 p-4 focus:outline-none"
                  >
                    {showOverview && <ConversationOverview {...overview} />}
                    {activeSessionId && executionPlan && (
                      <PlanApprovalCard
                        key={executionScope}
                        sessionId={activeSessionId}
                        conversationId={activeConversationId}
                        plan={executionPlan}
                        jobs={jobs}
                        executionBackend={executionBackend}
                        controlPlaneAvailable={controlPlaneAvailable}
                        exitPlanModeForExecution={planModeActive ? handleExitPlanMode : undefined}
                        approvalPromptTarget={approvalPromptKey && !dismissedPlanPrompts.has(approvalPromptKey) && !isTurnRunning
                          ? approvalPromptTarget : null}
                        onDismissApprovalPrompt={approvalPromptKey
                          ? () => setDismissedPlanPrompts(previous => new Set(previous).add(approvalPromptKey))
                          : undefined}
                        onRefreshPlan={() => {
                          const state = useAppStore.getState();
                          if (state.instanceKey !== instanceKey || state.activeSessionId !== activeSessionId ||
                              state.activeConversationId !== activeConversationId) return;
                          return reconcileSession('plan_action', {
                            onCursorSynced: (eid, epoch) => sseRef.current?.updateCursor(eid, epoch),
                          });
                        }}
                        onRequestSwitchManaged={() => void window.codexflow.switchToManaged()}
                      />
                    )}
                  </div>
                )}
              </div>
          </div>
        </main>

        <WorkspaceInspector
          open={isInspectorOpen}
          activeTab={inspectorTab}
          workMode={activeWorkMode}
          showJobsTab={showJobsTab}
          auth={auth}
          sessionId={activeSessionId}
          workspacePath={activeWorkspacePath}
          terminalWorkspacePath={terminalWorkspacePath}
          terminalWorkspaceKey={requestedTerminalWorkspace === terminalWorkspace ? terminalWorkspace : null}
          workspaceRevision={workspaceRevision}
          changes={changesQuery.data}
          changesLoading={changesQuery.isLoading}
          changesFetching={changesQuery.isFetching}
          changesError={changesQuery.error instanceof Error ? changesQuery.error.message : changesQuery.error ? String(changesQuery.error) : null}
          jobs={jobs}
          verificationReceipts={verificationReceipts}
          executionBackend={executionBackend}
          browserState={browserState}
          computerState={computerState}
          controlPlaneAvailable={controlPlaneAvailable}
          onBrowserStateUpdated={setBrowserState}
          onComputerStateUpdated={setComputerState}
          onComputerEmergencyStopped={() => void handleCancel()}
          onSelectTab={openWorkspaceInspectorTab}
          onClose={() => setInspectorOpen(false)}
          onRefreshChanges={() => void changesQuery.refetch()}
          onAttachWorkspaceFile={(file) =>
            setExternalAttachment({
              nonce: Date.now() + Math.random(),
              name: file.name,
              workspaceRelativePath: file.path,
              sizeBytes: file.sizeBytes,
            })
          }
          onVerifyJob={handleVerifyJob}
          onJobsMutated={refreshJobs}
        />
      </div>

      <StatusBar
        connection={connection}
        sseState={sseState}
        systemStatus={systemStatusQuery.data ?? null}
        contextWindow={contextWindow}
        updateState={appUpdateState}
        environmentIssueCount={environmentIssueCount}
        onOpenSettings={() => openSettingsTab('execution')}
        onOpenEnvironment={() => openSettingsTab('environment')}
        onOpenCommandPalette={() => setCommandPaletteOpen(true)}
        onOpenUpdates={() => setUpdateModalOpen(true)}
        onRestartBackend={() => void window.codexflow.restartBackend()}
      />

      <WelcomeWizardModal
        open={isWizardOpen}
        systemStatus={systemStatusQuery.data ?? null}
        modelSettings={modelSettingsQuery.data ?? null}
        controlPlaneAvailable={controlPlaneAvailable}
        onClose={() => setWizardOpen(false, true)}
        onSaved={refreshMetadata}
      />

      <SettingsModal
        open={isSettingsOpen}
        initialTab={settingsInitialTab}
        clientVersion={connection?.clientVersion ?? null}
        systemStatus={systemStatusQuery.data ?? null}
        executionSettings={executionSettingsQuery.data ?? null}
        modelSettings={modelSettingsQuery.data ?? null}
        browserSettings={browserSettingsQuery.data ?? null}
        computerSettings={computerSettingsQuery.data ?? null}
        controlPlaneAvailable={controlPlaneAvailable}
        onClose={() => setSettingsOpen(false)}
        onUpdated={refreshMetadata}
      />

      <CommandPaletteModal
        open={isCommandPaletteOpen}
        commands={commandPaletteItems}
        onOpenChange={setCommandPaletteOpen}
      />

      <UpdateModal
        open={isUpdateModalOpen}
        clientVersion={connection?.clientVersion ?? null}
        hostVersion={systemStatusQuery.data?.version ?? null}
        onOpenChange={setUpdateModalOpen}
      />

      <AboutModal
        open={isAboutOpen}
        clientVersion={connection?.clientVersion ?? null}
        hostVersion={systemStatusQuery.data?.version ?? null}
        onOpenChange={setAboutOpen}
      />
    </div>
  );
};
