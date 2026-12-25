<template>
  <div ref="pageElement" class="log-page" :style="availableHeight !== undefined ? { height: `${availableHeight}px` } : undefined">
    <a-form layout="inline" class="log-toolbar" style="margin-top:5px;margin-bottom:5px;align-items: center;">
      <!-- 日期控制 -->
      <a-form-item class="toolbar-item">
        <div class="date-control-group">
          <a-button type="text" @click="handleDateMinus" class="date-btn">
            <left-outlined />
          </a-button>
          <span class="current-date-text">{{ currentDateText }}</span>
          <a-button type="text" @click="handleDatePlus" class="date-btn" :disabled="isToday">
            <right-outlined />
          </a-button>
        </div>
      </a-form-item>

      <!-- info/debug/error单选按钮 -->
      <a-form-item class="toolbar-item">
        <a-radio-group class="log-type-radio-group" v-model:value="typeValue" @change="typeChange" button-style="solid">
          <a-radio-button value="info">INFO</a-radio-button>
          <a-radio-button value="debug">DEBUG</a-radio-button>
          <a-radio-button value="error">ERROR</a-radio-button>
        </a-radio-group>
      </a-form-item>

      <!-- 右侧操作按钮组：刷新 / 复制当前已加载 / 下载完整原始日志 -->
      <a-form-item class="toolbar-item toolbar-copy-item" style="margin-left: auto;">
        <div class="toolbar-actions">
          <a-button type="text" size="small" @click="refreshLogs" :loading="loading" class="action-btn" title="刷新最新500条日志">
            <template #icon><reload-outlined /></template>
            <span class="copy-btn-text">刷新</span>
          </a-button>
          <a-button type="text" size="small" @click="copyLogs" :disabled="loadedCount === 0" class="copy-btn" title="复制当前已加载日志">
            <template #icon><copy-outlined /></template>
            <span class="copy-btn-text">复制日志</span>
          </a-button>
          <a-button
            type="text"
            size="small"
            @click="downloadFullLogs"
            :loading="downloading"
            :disabled="!fileExists || totalBytes === 0"
            class="download-btn"
            title="下载完整原始日志文件"
          >
            <template #icon><download-outlined /></template>
            <span class="copy-btn-text">下载完整</span>
          </a-button>
        </div>
      </a-form-item>
    </a-form>

    <div class="container">
      <a-card title="" :bordered="true" class="log-card" :class="{ 'log-error': typeValue === 'error', 'log-info': typeValue === 'info' }">
        <div class="log-card-header">
          <div class="log-card-title">
            <span class="log-status-dot"></span>
            <span>{{ typeValue === 'error' ? '错误日志' : typeValue === 'info' ? '信息日志' : '调试日志' }}</span>
          </div>
          <div class="log-header-meta">
            <span v-if="fileExists && totalBytes > 0" class="log-count-badge">
              {{ hasMore ? `最新 ${loadedCount} 条` : `全部 ${loadedCount} 条` }} · {{ formatBytes(totalBytes) }}
            </span>
            <span class="log-date-badge">{{ currentDateText }}</span>
          </div>
        </div>

        <div class="log-body-wrapper">
          <div v-if="loading" class="log-loading-overlay">
            <a-spin tip="正在读取最新 500 条日志..." />
          </div>

          <div ref="scrollViewportRef" class="card-width-pre" @scroll.passive="handleViewportScroll">
            <template v-if="logChunks.length > 0">
              <pre v-for="(chunk, index) in logChunks" :key="index" class="log-chunk">{{ chunk }}</pre>

              <div class="log-pagination-bar">
                <template v-if="hasMore">
                  <a-button size="small" :loading="loadingMore" @click="loadMoreLogs" class="load-more-btn">
                    {{ loadingMore ? '正在加载更早日志...' : `加载更早 ${LOG_PAGE_SIZE} 条日志` }}
                  </a-button>
                  <span class="log-pagination-hint">如需搜索或查看全量记录，可点击右上角「下载完整」</span>
                </template>
                <span v-else class="log-pagination-end">— 已加载全部 {{ loadedCount }} 条日志 —</span>
              </div>
            </template>

            <div v-else-if="!loading" class="log-empty-state">
              {{ emptyStateText }}
            </div>
          </div>
        </div>
      </a-card>
    </div>
  </div>
</template>

<script lang="ts" setup>
import { ref, shallowRef, onMounted, onDeactivated, onBeforeUnmount, computed } from 'vue';
import axios from 'axios';
import { useApiStore } from '@/store';
import { createLogRequestController, type LogRequestController } from '@/store/coreapi';
import dayjs, { Dayjs } from 'dayjs';
import {
  LeftOutlined,
  RightOutlined,
  CopyOutlined,
  DownloadOutlined,
  ReloadOutlined,
} from '@ant-design/icons-vue';
import { message } from 'ant-design-vue';
import { useAvailablePageHeight } from '@/utils/useAvailablePageHeight';

const LOG_PAGE_SIZE = 500;
const CHUNK_LINE_COUNT = 50;
const LOG_TIME_REGEX = /(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})\.\d+\s+[+-]\d{2}:\d{2}/g;

const { pageElement, availableHeight } = useAvailablePageHeight();

dayjs.locale('zh-cn');

const currentDate = ref<Dayjs>(dayjs());
const typeValue = ref<string>('info');
const scrollViewportRef = ref<HTMLElement>();

const loading = ref<boolean>(false);
const loadingMore = ref<boolean>(false);
const downloading = ref<boolean>(false);
const fileExists = ref<boolean>(false);
const hasMore = ref<boolean>(false);
const nextCursor = ref<number | null>(null);
const totalBytes = ref<number>(0);
const loadedCount = ref<number>(0);
const emptyStateText = ref<string>('');

// 使用 shallowRef + 50条分块渲染，结合 CSS content-visibility: auto 彻底消除大文本单节点排版卡死
const logChunks = shallowRef<string[]>([]);
let loadedEntries: string[] = [];
let logRequestId = 0;
let activeRequestController: LogRequestController | null = null;

const currentDateText = computed(() => {
  return currentDate.value.format('YYYYMMDD');
});

const isToday = computed(() => {
  return currentDate.value.isSame(dayjs(), 'day');
});

const cancelActiveRequest = () => {
  if (activeRequestController) {
    activeRequestController.abort();
    activeRequestController = null;
  }
};

const formatLogTime = (entry: string): string => {
  return entry.replace(LOG_TIME_REGEX, '$1');
};

const buildChunks = (entries: string[]): string[] => {
  const chunks: string[] = [];
  for (let i = 0; i < entries.length; i += CHUNK_LINE_COUNT) {
    chunks.push(entries.slice(i, i + CHUNK_LINE_COUNT).join('\n'));
  }
  return chunks;
};

const formatBytes = (bytes: number): string => {
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KiB`;
  return `${(bytes / (1024 * 1024)).toFixed(2)} MiB`;
};

const isCanceledRequest = (err: any, controller: LogRequestController): boolean => {
  return (
    controller.isAborted() ||
    axios.isCancel(err) ||
    err?.code === 'ERR_CANCELED' ||
    err?.name === 'CanceledError' ||
    err?.name === 'AbortError'
  );
};

const loadLogs = async () => {
  cancelActiveRequest();
  const requestId = ++logRequestId;
  const controller = createLogRequestController();
  activeRequestController = controller;

  const targetType = typeValue.value;
  const targetDate = currentDateText.value;

  loading.value = true;
  loadingMore.value = false;
  emptyStateText.value = '';

  try {
    const page = await useApiStore().apiGetLogPage(targetType, targetDate, {
      limit: LOG_PAGE_SIZE,
      cursor: null,
      controller,
      silent: true,
    });

    if (requestId !== logRequestId || controller.isAborted()) return;

    fileExists.value = page.fileExists;
    totalBytes.value = page.totalBytes ?? 0;
    hasMore.value = Boolean(page.hasMore);
    nextCursor.value = page.nextCursor ?? null;

    const formattedItems = (page.items ?? []).map((item) => formatLogTime(String(item ?? '')));
    loadedEntries = formattedItems;
    loadedCount.value = formattedItems.length;
    logChunks.value = buildChunks(formattedItems);

    if (!page.fileExists || formattedItems.length === 0) {
      emptyStateText.value = `${targetDate}，没有发现 ${targetType} 的日志`;
    }

    if (scrollViewportRef.value) {
      scrollViewportRef.value.scrollTop = 0;
    }
  } catch (err: any) {
    if (requestId !== logRequestId || isCanceledRequest(err, controller)) return;
    console.error('加载日志失败：', err);
    loadedEntries = [];
    loadedCount.value = 0;
    logChunks.value = [];
    hasMore.value = false;
    nextCursor.value = null;
    emptyStateText.value = '日志加载失败，请稍后重试';
  } finally {
    if (requestId === logRequestId) {
      loading.value = false;
      if (activeRequestController === controller) {
        activeRequestController = null;
      }
    }
  }
};

const loadMoreLogs = async () => {
  if (loading.value || loadingMore.value || !hasMore.value || nextCursor.value === null) {
    return;
  }

  cancelActiveRequest();
  const requestId = logRequestId;
  const controller = createLogRequestController();
  activeRequestController = controller;
  loadingMore.value = true;

  try {
    const page = await useApiStore().apiGetLogPage(typeValue.value, currentDateText.value, {
      limit: LOG_PAGE_SIZE,
      cursor: nextCursor.value,
      controller,
      silent: true,
    });

    if (requestId !== logRequestId || controller.isAborted()) return;

    const formattedItems = (page.items ?? []).map((item) => formatLogTime(String(item ?? '')));
    if (formattedItems.length > 0) {
      loadedEntries.push(...formattedItems);
      loadedCount.value = loadedEntries.length;
      // 重建尾部非满块并追加新块，保持既有 DOM 节点引用稳定，滚动位置不跳动
      logChunks.value = buildChunks(loadedEntries);
    }

    totalBytes.value = page.totalBytes ?? totalBytes.value;
    hasMore.value = Boolean(page.hasMore) && formattedItems.length > 0;
    nextCursor.value = hasMore.value ? (page.nextCursor ?? null) : null;
  } catch (err: any) {
    if (requestId !== logRequestId || isCanceledRequest(err, controller)) return;
    console.error('加载更早日志失败：', err);
    message.error('加载更早日志失败，请稍后重试');
  } finally {
    if (requestId === logRequestId) {
      loadingMore.value = false;
      if (activeRequestController === controller) {
        activeRequestController = null;
      }
    }
  }
};

const handleViewportScroll = () => {
  // 预留被动滚动监听，避免主线程滚动阻塞；通过底部显式按钮按需加载更早 500 条，防止拖拽滚动条瞬间加载全量文件
};

const handleDateMinus = () => {
  currentDate.value = currentDate.value.subtract(1, 'day');
  loadLogs();
};

const handleDatePlus = () => {
  if (isToday.value) return;
  currentDate.value = currentDate.value.add(1, 'day');
  loadLogs();
};

const typeChange = (e: any) => {
  typeValue.value = e.target.value;
  loadLogs();
};

const refreshLogs = () => {
  loadLogs();
};

// 复制当前已加载日志（使用屏外隐藏 textarea 降级，避免局域网 HTTP 环境下产生页面大重排）
const copyLogs = async () => {
  if (loadedEntries.length === 0) {
    message.warning('暂无可复制的日志内容');
    return;
  }

  const text = loadedEntries.join('\n');
  try {
    if (navigator.clipboard && typeof navigator.clipboard.writeText === 'function') {
      await navigator.clipboard.writeText(text);
      message.success(`已复制当前加载的 ${loadedEntries.length} 条日志`);
      return;
    }
    throw new Error('Clipboard API unavailable');
  } catch {
    const textArea = document.createElement('textarea');
    textArea.value = text;
    textArea.setAttribute('readonly', 'readonly');
    textArea.style.position = 'fixed';
    textArea.style.top = '-9999px';
    textArea.style.left = '-9999px';
    textArea.style.opacity = '0';
    document.body.appendChild(textArea);
    textArea.select();
    try {
      document.execCommand('copy');
      message.success(`已复制当前加载的 ${loadedEntries.length} 条日志`);
    } catch (copyErr) {
      console.error('复制失败：', copyErr);
      message.error('复制失败，请使用「下载完整」获取日志文件');
    } finally {
      document.body.removeChild(textArea);
    }
  }
};

// 流式下载完整原始日志文件（不经过字符串解码与 DOM 渲染，数十 MB 文件亦可瞬间下载）
const downloadFullLogs = async () => {
  if (!fileExists.value || downloading.value) return;
  downloading.value = true;
  const targetType = typeValue.value;
  const targetDate = currentDateText.value;

  try {
    const blob = await useApiStore().apiDownloadLogFile(targetType, targetDate);
    const objectUrl = URL.createObjectURL(blob);
    const link = document.createElement('a');
    link.href = objectUrl;
    link.download = `log-${targetType}-${targetDate}.txt`;
    document.body.appendChild(link);
    link.click();
    document.body.removeChild(link);
    setTimeout(() => URL.revokeObjectURL(objectUrl), 1000);
  } catch (err) {
    console.error('下载完整日志失败：', err);
    message.error('下载日志文件失败，请稍后重试');
  } finally {
    downloading.value = false;
  }
};

onMounted(() => {
  loadLogs();
});

onDeactivated(() => {
  cancelActiveRequest();
});

onBeforeUnmount(() => {
  cancelActiveRequest();
});
</script>

<style lang="less" scoped>
.log-page {
  width: 100%;
  min-height: 0;
  display: flex;
  flex-direction: column;
  overflow: hidden;
  padding: 14px;
  box-sizing: border-box;
  background: radial-gradient(circle at 100% 0, rgba(124, 58, 237, 0.06), transparent 30%),
    linear-gradient(180deg, #f8fafc 0%, #f5f7fa 100%);
}

/* 工具栏 */
.log-toolbar {
  flex: 0 0 auto;
  width: 100%;
  min-height: 58px;
  margin: 0 0 12px !important;
  padding: 10px 12px !important;
  display: flex;
  align-items: center;
  gap: 10px;
  box-sizing: border-box;
  border: 1px solid #e7ecf2;
  border-radius: 14px;
  background: rgba(255, 255, 255, 0.95);
  box-shadow: 0 6px 20px rgba(31, 45, 61, 0.055);
  backdrop-filter: blur(10px);
}

:deep(.log-toolbar .ant-form-item) {
  margin: 0 !important;
}

.toolbar-copy-item {
  margin-left: auto !important;
}

.toolbar-actions {
  display: inline-flex;
  align-items: center;
  gap: 8px;
}

/* 日期切换 */
.date-control-group {
  min-width: 210px;
  height: 36px;
  padding: 3px 5px;
  display: grid;
  grid-template-columns: 34px minmax(110px, 1fr) 34px;
  align-items: center;
  gap: 4px;
  box-sizing: border-box;
  border: 1px solid #e2e7ee;
  border-radius: 10px;
  background: #f8fafc;
}

.date-btn {
  width: 30px !important;
  height: 30px !important;
  padding: 0 !important;
  display: inline-flex !important;
  align-items: center;
  justify-content: center;
  border-radius: 8px !important;
  color: #6f7a86 !important;
}

.date-btn:not(:disabled):hover {
  color: #7c3aed !important;
  background: rgba(124, 58, 237, 0.08) !important;
}

.date-btn:disabled {
  color: #c2c8cf !important;
  background: transparent !important;
}

.current-date-text {
  min-width: 0;
  color: #27333d;
  font-size: 14px;
  line-height: 1;
  font-weight: 700;
  text-align: center;
  letter-spacing: 0.5px;
  font-variant-numeric: tabular-nums;
}

/* 日志类型切换 */
:deep(.log-type-radio-group) {
  display: inline-flex;
}

:deep(.log-type-radio-group .ant-radio-button-wrapper) {
  min-width: 82px;
  height: 36px;
  padding: 0 16px;
  color: #64707d;
  border-color: #e2e7ee;
  background: #ffffff;
  font-size: 12px;
  line-height: 34px;
  font-weight: 700;
  text-align: center;
  letter-spacing: 0.4px;
  box-shadow: none;
}

:deep(.log-type-radio-group .ant-radio-button-wrapper:first-child) {
  border-radius: 10px 0 0 10px !important;
}

:deep(.log-type-radio-group .ant-radio-button-wrapper:last-child) {
  border-radius: 0 10px 10px 0 !important;
}

:deep(.log-type-radio-group .ant-radio-button-wrapper:nth-child(2).ant-radio-button-wrapper-checked) {
  color: #ffffff !important;
  border-color: #7c3aed !important;
  background: #7c3aed !important;
  box-shadow: -1px 0 0 0 #7c3aed !important;
}

:deep(.log-type-radio-group .ant-radio-button-wrapper:nth-child(2).ant-radio-button-wrapper-checked:hover) {
  border-color: #6d28d9 !important;
  background: #6d28d9 !important;
}

:deep(.log-type-radio-group .ant-radio-button-wrapper:first-child.ant-radio-button-wrapper-checked) {
  color: #ffffff !important;
  border-color: #22a45a !important;
  background: #22a45a !important;
  box-shadow: -1px 0 0 0 #22a45a !important;
}

:deep(.log-type-radio-group .ant-radio-button-wrapper:first-child.ant-radio-button-wrapper-checked:hover) {
  border-color: #178844 !important;
  background: #178844 !important;
}

:deep(.log-type-radio-group .ant-radio-button-wrapper:last-child.ant-radio-button-wrapper-checked) {
  color: #ffffff !important;
  border-color: #ef4444 !important;
  background: #ef4444 !important;
  box-shadow: -1px 0 0 0 #ef4444 !important;
}

:deep(.log-type-radio-group .ant-radio-button-wrapper:last-child.ant-radio-button-wrapper-checked:hover) {
  border-color: #dc2626 !important;
  background: #dc2626 !important;
}

:deep(.log-type-radio-group .ant-radio-button-wrapper:not(.ant-radio-button-wrapper-checked):hover) {
  color: #7c3aed !important;
  border-color: #b8a0f3 !important;
}

/* 操作按钮 */
.action-btn,
.copy-btn,
.download-btn {
  height: 36px !important;
  padding: 0 13px !important;
  display: inline-flex !important;
  align-items: center;
  justify-content: center;
  gap: 6px;
  border-radius: 9px !important;
  font-size: 12px;
  font-weight: 600;
}

.action-btn {
  color: #4b5563 !important;
  background: #f1f5f9 !important;
}

.action-btn:hover {
  color: #1f2937 !important;
  background: #e2e8f0 !important;
}

.copy-btn {
  color: #7c3aed !important;
  background: rgba(124, 58, 237, 0.07) !important;
}

.copy-btn:not(:disabled):hover {
  color: #ffffff !important;
  background: #7c3aed !important;
}

.download-btn {
  color: #0284c7 !important;
  background: rgba(2, 132, 199, 0.08) !important;
}

.download-btn:not(:disabled):hover {
  color: #ffffff !important;
  background: #0284c7 !important;
}

.copy-btn:disabled,
.download-btn:disabled {
  opacity: 0.45;
}

.copy-btn-text {
  line-height: 1;
}

/* 日志主体 */
.container {
  flex: 1 1 0;
  min-height: 0;
  display: flex;
  width: 100%;
  margin: 0;
  padding: 0;
  box-sizing: border-box;
}

:deep(.log-card.ant-card) {
  flex: 1 1 0;
  min-height: 0;
  display: flex;
  overflow: hidden;
  border: 1px solid #e4e9ef !important;
  border-radius: 14px !important;
  background: #ffffff;
  box-shadow: 0 8px 26px rgba(31, 45, 61, 0.06);
}

:deep(.log-card .ant-card-body) {
  width: 100%;
  height: 100%;
  display: flex;
  flex-direction: column;
  min-height: 0;
  padding: 0 !important;
  overflow: hidden;
  box-sizing: border-box;
}

.log-card-header {
  flex: 0 0 auto;
  min-height: 48px;
  padding: 0 14px;
  display: flex;
  align-items: center;
  justify-content: space-between;
  gap: 12px;
  border-bottom: 1px solid #e8edf2;
  background: #f8fafc;
}

.log-card-title {
  min-width: 0;
  display: inline-flex;
  align-items: center;
  gap: 8px;
  color: #33404b;
  font-size: 13px;
  font-weight: 700;
}

.log-header-meta {
  display: inline-flex;
  align-items: center;
  gap: 8px;
}

.log-count-badge {
  padding: 4px 9px;
  border-radius: 999px;
  color: #5b6673;
  background: #eef2f6;
  font-size: 11px;
  line-height: 1.2;
  font-weight: 600;
  font-variant-numeric: tabular-nums;
}

.log-status-dot {
  width: 8px;
  height: 8px;
  border-radius: 50%;
  background: #22a45a;
  box-shadow: 0 0 0 4px rgba(34, 164, 90, 0.12);
}

.log-error .log-status-dot {
  background: #ef4444;
  box-shadow: 0 0 0 4px rgba(239, 68, 68, 0.12);
}

.log-date-badge {
  padding: 4px 8px;
  border-radius: 999px;
  color: #7d8894;
  background: #edf1f5;
  font-size: 10px;
  line-height: 1.2;
  font-weight: 600;
  font-variant-numeric: tabular-nums;
}

.log-body-wrapper {
  position: relative;
  flex: 1 1 0;
  min-height: 0;
  display: flex;
  flex-direction: column;
  overflow: hidden;
}

.log-loading-overlay {
  position: absolute;
  inset: 0;
  z-index: 5;
  display: flex;
  align-items: center;
  justify-content: center;
  background: rgba(255, 255, 255, 0.72);
  backdrop-filter: blur(2px);
}

.card-width-pre {
  width: 100% !important;
  min-width: 100%;
  min-height: 0;
  flex: 1 1 0;
  margin: 0 !important;
  padding: 16px 18px;
  box-sizing: border-box;
  overflow: auto;
  color: #33404b;
  background: linear-gradient(180deg, #ffffff 0%, #fbfcfd 100%);
  font-family: 'JetBrains Mono', 'Cascadia Code', Consolas, 'Microsoft YaHei Mono', monospace;
  font-size: 12px;
  line-height: 1.72;
  tab-size: 2;
  font-variant-numeric: tabular-nums;

  &::selection {
    color: #ffffff;
    background: rgba(124, 58, 237, 0.75);
  }

  &::-webkit-scrollbar {
    width: 8px;
    height: 8px;
  }

  &::-webkit-scrollbar-track {
    background: transparent;
  }

  &::-webkit-scrollbar-thumb {
    border: 2px solid transparent;
    border-radius: 999px;
    background: rgba(100, 111, 123, 0.28);
    background-clip: padding-box;
  }

  &::-webkit-scrollbar-thumb:hover {
    background: rgba(100, 111, 123, 0.46);
    background-clip: padding-box;
  }
}

.log-chunk {
  margin: 0;
  padding: 0;
  font: inherit;
  color: inherit;
  background: transparent;
  white-space: pre-wrap;
  word-break: break-word;
  content-visibility: auto;
  contain-intrinsic-size: auto 1030px;

  &::selection {
    color: #ffffff;
    background: rgba(124, 58, 237, 0.75);
  }
}

.log-pagination-bar {
  margin-top: 14px;
  padding-top: 12px;
  border-top: 1px dashed #e5eaf0;
  display: flex;
  flex-direction: column;
  align-items: center;
  gap: 6px;
}

.load-more-btn {
  border-radius: 8px !important;
  font-size: 12px;
  font-weight: 600;
}

.log-pagination-hint {
  color: #8b95a1;
  font-size: 11px;
}

.log-pagination-end {
  color: #9aa3ae;
  font-size: 11px;
}

.log-empty-state {
  padding: 36px 16px;
  text-align: center;
  color: #8a94a0;
  font-size: 13px;
}

.log-error .card-width-pre {
  color: #c9343c !important;
  background: linear-gradient(180deg, #fffdfd 0%, #fffafa 100%);
}

/* 暗色主题 */
html.dark-mode .log-page {
  background: radial-gradient(circle at 100% 0, rgba(124, 58, 237, 0.12), transparent 30%), #141426;
}

html.dark-mode .log-toolbar {
  border-color: #303247;
  background: rgba(27, 27, 49, 0.94);
  box-shadow: none;
}

html.dark-mode .date-control-group {
  border-color: #34364c;
  background: #202037;
}

html.dark-mode .date-btn {
  color: #aeb1bd !important;
}

html.dark-mode .date-btn:not(:disabled):hover {
  color: #c7a6ff !important;
  background: rgba(169, 112, 255, 0.12) !important;
}

html.dark-mode .date-btn:disabled {
  color: #5f6172 !important;
}

html.dark-mode .current-date-text {
  color: #eceef3;
}

html.dark-mode .log-page :deep(.log-type-radio-group .ant-radio-button-wrapper) {
  color: #bfc1cd;
  border-color: #34364c;
  background: #202037;
}

html.dark-mode .action-btn {
  color: #cfd2df !important;
  background: #262742 !important;
}

html.dark-mode .action-btn:hover {
  color: #ffffff !important;
  background: #343659 !important;
}

html.dark-mode .copy-btn {
  color: #c7a6ff !important;
  background: rgba(169, 112, 255, 0.13) !important;
}

html.dark-mode .copy-btn:not(:disabled):hover {
  color: #ffffff !important;
  background: #7c3aed !important;
}

html.dark-mode .download-btn {
  color: #7dd3fc !important;
  background: rgba(56, 189, 248, 0.13) !important;
}

html.dark-mode .download-btn:not(:disabled):hover {
  color: #ffffff !important;
  background: #0284c7 !important;
}

html.dark-mode .log-page :deep(.log-card.ant-card) {
  border-color: #303247 !important;
  background: #1b1b31 !important;
  box-shadow: none;
}

html.dark-mode .log-card-header {
  border-bottom-color: #303247;
  background: #202037;
}

html.dark-mode .log-card-title {
  color: #e6e7ed;
}

html.dark-mode .log-count-badge,
html.dark-mode .log-date-badge {
  color: #a7a9b5;
  background: #2a2b43;
}

html.dark-mode .log-loading-overlay {
  background: rgba(24, 24, 44, 0.72);
}

html.dark-mode .card-width-pre {
  color: #cfd1da;
  background: linear-gradient(180deg, #1b1b31 0%, #18182c 100%);
}

html.dark-mode .log-error .card-width-pre {
  color: #ff8a8f !important;
  background: linear-gradient(180deg, #211b2d 0%, #1c1929 100%);
}

html.dark-mode .log-pagination-bar {
  border-top-color: #303247;
}

html.dark-mode .card-width-pre::-webkit-scrollbar-thumb {
  background: rgba(210, 212, 225, 0.25);
  background-clip: padding-box;
}

/* 响应式 */
@media (max-width: 768px) {
  .log-page {
    padding: 9px;
  }

  .log-toolbar {
    padding: 9px !important;
    flex-wrap: wrap;
    gap: 8px;
  }

  .date-control-group {
    min-width: 190px;
  }

  .toolbar-copy-item {
    margin-left: 0 !important;
  }

  .copy-btn-text {
    display: none;
  }

  .action-btn,
  .copy-btn,
  .download-btn {
    width: 36px !important;
    padding: 0 !important;
  }

  .card-width-pre {
    min-height: 0;
    padding: 13px;
    font-size: 11px;
  }
}

@media (max-width: 480px) {
  .log-toolbar {
    display: grid !important;
    grid-template-columns: 1fr auto;
  }

  .toolbar-item:first-child {
    grid-column: 1 / -1;
  }

  .date-control-group {
    width: 100%;
    min-width: 0;
  }

  :deep(.log-type-radio-group .ant-radio-button-wrapper) {
    min-width: 72px;
    padding: 0 10px;
  }
}
</style>
