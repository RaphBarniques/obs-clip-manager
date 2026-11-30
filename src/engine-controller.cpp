#include "engine-controller.hpp"

#include <obs-frontend-api.h>
#include <obs-module.h>

#include <QAction>
#include <QCoreApplication>
#include <QDir>
#include <QFileInfo>
#include <QDialog>
#include <QDialogButtonBox>
#include <QFormLayout>
#include <QHBoxLayout>
#include <QLabel>
#include <QList>
#include <QPushButton>
#include <QTimer>
#include <QWidget>

#ifdef _WIN32
#include <Windows.h>
#include <Pdh.h>
#include <PdhMsg.h>
#include <Psapi.h>
#include <TlHelp32.h>
#pragma comment(lib, "Psapi.lib")
#pragma comment(lib, "Pdh.lib")
#endif

#ifdef _WIN32
static QList<DWORD> processTree(DWORD rootPid)
{
  QList<DWORD> result{rootPid};
  bool added = true;
  while (added) {
    added = false;
    HANDLE snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
    if (snapshot == INVALID_HANDLE_VALUE) break;
    PROCESSENTRY32 entry{}; entry.dwSize = sizeof(entry);
    if (Process32First(snapshot, &entry)) do {
      if (result.contains(entry.th32ParentProcessID) && !result.contains(entry.th32ProcessID)) { result.append(entry.th32ProcessID); added = true; }
    } while (Process32Next(snapshot, &entry));
    CloseHandle(snapshot);
  }
  return result;
}
#endif

EngineController::EngineController(QObject *parent) : QObject(parent)
{
#ifdef _WIN32
  PDH_HQUERY query = nullptr;
  PDH_HCOUNTER counter = nullptr;
  if (PdhOpenQueryW(nullptr, 0, &query) == ERROR_SUCCESS &&
      PdhAddEnglishCounterW(query, L"\\GPU Engine(*)\\Utilization Percentage", 0, &counter) == ERROR_SUCCESS) {
    gpuQuery_ = query;
    gpuCounter_ = counter;
    PdhCollectQueryData(query);
  } else if (query) {
    PdhCloseQuery(query);
  }
#endif
  process_.setProcessChannelMode(QProcess::SeparateChannels);
  connect(&process_, &QProcess::stateChanged, this, [this] { updateActions(); });
  connect(&process_, &QProcess::readyReadStandardError, this, [this] {
    const QByteArray message = process_.readAllStandardError().trimmed();
    if (!message.isEmpty())
      blog(LOG_INFO, "[engine] %s", message.constData());
  });
  connect(&process_, &QProcess::errorOccurred, this, [](QProcess::ProcessError error) {
    blog(LOG_ERROR, "Clip Manager engine process error: %d", static_cast<int>(error));
  });
  connect(&process_, qOverload<int, QProcess::ExitStatus>(&QProcess::finished), this, [this](int code, QProcess::ExitStatus status) {
    const QByteArray details = process_.readAllStandardError().trimmed();
    blog(LOG_ERROR, "Clip Manager engine stopped (code=%d, status=%d): %s", code, static_cast<int>(status), details.constData());
  });
}

EngineController::~EngineController()
{
  stop();
#ifdef _WIN32
  if (gpuQuery_) PdhCloseQuery(static_cast<PDH_HQUERY>(gpuQuery_));
#endif
}

void EngineController::installToolsMenu()
{
  menuAction_ = static_cast<QAction *>(obs_frontend_add_tools_menu_qaction("Clip Manager…"));
  connect(menuAction_, &QAction::triggered, this, &EngineController::showStatusWindow);
  updateActions();
}

bool EngineController::start()
{
  if (isRunning())
    return true;

  const QString executable = resolveEnginePath();
  if (!QFileInfo::exists(executable)) {
    blog(LOG_ERROR, "Clip Manager engine not found: %s", executable.toUtf8().constData());
    return false;
  }

  process_.setProgram(executable);
  process_.setWorkingDirectory(QFileInfo(executable).absolutePath());
  process_.start();
  const bool started = process_.waitForStarted(5000);
  if (started) {
    uptime_.start(); sampleClock_.start(); lastCpuTime_ = 0; lastSampleMs_ = 0;
  }
  blog(started ? LOG_INFO : LOG_ERROR, "Clip Manager engine %s", started ? "started" : "failed to start");
  updateActions();
  return started;
}

void EngineController::stop()
{
  if (!isRunning())
    return;
  process_.terminate();
  if (!process_.waitForFinished(3000)) {
    process_.kill();
    process_.waitForFinished(1000);
  }
  blog(LOG_INFO, "Clip Manager engine stopped");
  updateActions();
}

bool EngineController::isRunning() const
{
  return process_.state() != QProcess::NotRunning;
}

void EngineController::updateActions()
{
  const bool running = isRunning();
  if (startButton_) startButton_->setEnabled(!running);
  if (stopButton_) stopButton_->setEnabled(running);
  refreshStatistics();
  emit runningChanged(running);
}

void EngineController::showStatusWindow()
{
  if (statusDialog_) { statusDialog_->show(); statusDialog_->raise(); statusDialog_->activateWindow(); return; }
  auto *parent = static_cast<QWidget *>(obs_frontend_get_main_window());
  auto *dialog = new QDialog(parent, Qt::Tool); statusDialog_ = dialog;
  dialog->setAttribute(Qt::WA_DeleteOnClose); dialog->setWindowTitle("Clip Manager"); dialog->setMinimumWidth(330);
  auto *layout = new QFormLayout(dialog);
  stateLabel_ = new QLabel; pidLabel_ = new QLabel; uptimeLabel_ = new QLabel; memoryLabel_ = new QLabel; cpuLabel_ = new QLabel; gpuLabel_ = new QLabel;
  layout->addRow("État du moteur :", stateLabel_); layout->addRow("PID :", pidLabel_); layout->addRow("Temps d’activité :", uptimeLabel_); layout->addRow("Mémoire :", memoryLabel_); layout->addRow("Processeur :", cpuLabel_); layout->addRow("GPU :", gpuLabel_);
  auto *buttons = new QHBoxLayout; startButton_ = new QPushButton("Démarrer"); stopButton_ = new QPushButton("Arrêter"); auto *close = new QPushButton("Fermer");
  buttons->addWidget(startButton_); buttons->addWidget(stopButton_); buttons->addStretch(); buttons->addWidget(close); layout->addRow(buttons);
  connect(startButton_, &QPushButton::clicked, this, [this] { start(); }); connect(stopButton_, &QPushButton::clicked, this, &EngineController::stop); connect(close, &QPushButton::clicked, dialog, &QDialog::close);
  auto *timer = new QTimer(dialog); timer->setInterval(1000); connect(timer, &QTimer::timeout, this, &EngineController::refreshStatistics); timer->start();
  connect(dialog, &QObject::destroyed, this, [this] { stateLabel_ = pidLabel_ = uptimeLabel_ = memoryLabel_ = cpuLabel_ = gpuLabel_ = nullptr; startButton_ = stopButton_ = nullptr; });
  updateActions(); dialog->show();
}

void EngineController::refreshStatistics()
{
  if (!stateLabel_) return;
  const bool running = isRunning(); stateLabel_->setText(running ? "En fonction" : "Arrêté"); stateLabel_->setStyleSheet(running ? "color:#38c878;font-weight:600" : "color:#d36b6b;font-weight:600");
  startButton_->setEnabled(!running); stopButton_->setEnabled(running);
  if (!running) { pidLabel_->setText("—"); uptimeLabel_->setText("—"); memoryLabel_->setText("—"); cpuLabel_->setText("—"); gpuLabel_->setText("—"); return; }
  pidLabel_->setText(QString::number(process_.processId()));
  const qint64 seconds = uptime_.isValid() ? uptime_.elapsed() / 1000 : 0; uptimeLabel_->setText(QString("%1:%2:%3").arg(seconds / 3600, 2, 10, QLatin1Char('0')).arg((seconds / 60) % 60, 2, 10, QLatin1Char('0')).arg(seconds % 60, 2, 10, QLatin1Char('0')));
#ifdef _WIN32
  quint64 totalCpu = 0, totalMemory = 0; int processCount = 0;
  const QList<DWORD> pids = processTree(static_cast<DWORD>(process_.processId()));
  for (DWORD pid : pids) {
    HANDLE handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_VM_READ, FALSE, pid); if (!handle) continue;
    PROCESS_MEMORY_COUNTERS counters{}; counters.cb = sizeof(counters); if (GetProcessMemoryInfo(handle, &counters, sizeof(counters))) totalMemory += counters.WorkingSetSize;
    FILETIME creation{}, exit{}, kernel{}, user{}; if (GetProcessTimes(handle, &creation, &exit, &kernel, &user)) { ULARGE_INTEGER k{}, u{}; k.LowPart = kernel.dwLowDateTime; k.HighPart = kernel.dwHighDateTime; u.LowPart = user.dwLowDateTime; u.HighPart = user.dwHighDateTime; totalCpu += k.QuadPart + u.QuadPart; }
    CloseHandle(handle); ++processCount;
  }
  memoryLabel_->setText(QString::number(totalMemory / 1048576.0, 'f', 1) + QString(" Mo (%1 processus)").arg(processCount));
  const qint64 now = sampleClock_.elapsed();
  if (lastSampleMs_ > 0 && now > lastSampleMs_ && totalCpu >= lastCpuTime_) { SYSTEM_INFO info{}; GetSystemInfo(&info); const double cpu = (totalCpu - lastCpuTime_) / (double((now - lastSampleMs_) * 10000) * qMax<DWORD>(1, info.dwNumberOfProcessors)) * 100.0; cpuLabel_->setText(QString::number(qBound(0.0, cpu, 100.0), 'f', 1) + " %"); } else cpuLabel_->setText("Mesure…"); lastCpuTime_ = totalCpu; lastSampleMs_ = now;
  if (gpuQuery_ && gpuCounter_ && PdhCollectQueryData(static_cast<PDH_HQUERY>(gpuQuery_)) == ERROR_SUCCESS) {
    DWORD bytes = 0, count = 0;
    PDH_STATUS status = PdhGetFormattedCounterArrayW(static_cast<PDH_HCOUNTER>(gpuCounter_), PDH_FMT_DOUBLE, &bytes, &count, nullptr);
    if (status == PDH_MORE_DATA && bytes > 0) {
      QByteArray buffer; buffer.resize(static_cast<int>(bytes));
      auto *items = reinterpret_cast<PDH_FMT_COUNTERVALUE_ITEM_W *>(buffer.data());
      if (PdhGetFormattedCounterArrayW(static_cast<PDH_HCOUNTER>(gpuCounter_), PDH_FMT_DOUBLE, &bytes, &count, items) == ERROR_SUCCESS) {
        double usage = 0.0;
        for (DWORD i = 0; i < count; ++i) {
          const QString instance = QString::fromWCharArray(items[i].szName);
          bool belongsToTree = false;
          for (DWORD pid : pids) if (instance.contains(QString("pid_%1_").arg(pid), Qt::CaseInsensitive)) { belongsToTree = true; break; }
          if (belongsToTree && items[i].FmtValue.CStatus == ERROR_SUCCESS) usage += qMax(0.0, items[i].FmtValue.doubleValue);
        }
        gpuLabel_->setText(QString::number(qBound(0.0, usage, 100.0), 'f', 1) + " %");
      } else gpuLabel_->setText("Indisponible");
    } else gpuLabel_->setText("Mesure…");
  } else gpuLabel_->setText("Indisponible");
#endif
}

QString EngineController::resolveEnginePath() const
{
  char *modulePath = obs_module_file("engine/ClipManager.Engine.exe");
  const QString packaged = modulePath ? QString::fromUtf8(modulePath) : QString();
  bfree(modulePath);
  if (QFileInfo::exists(packaged))
    return QDir::cleanPath(packaged);

  const QDir appDir(QCoreApplication::applicationDirPath());
  return QDir::cleanPath(appDir.absoluteFilePath("../../../ClipManager.Engine.exe"));
}
