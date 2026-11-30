#pragma once

#include <QObject>
#include <QProcess>
#include <QElapsedTimer>
#include <QPointer>

class QAction;
class QDialog;
class QLabel;
class QPushButton;

class EngineController final : public QObject {
  Q_OBJECT

public:
  explicit EngineController(QObject *parent = nullptr);
  ~EngineController() override;

  void installToolsMenu();
  bool start();
  void stop();
  bool isRunning() const;

signals:
  void runningChanged(bool running);

private slots:
  void updateActions();
  void showStatusWindow();
  void refreshStatistics();

private:
  QString resolveEnginePath() const;

  QProcess process_;
  QAction *menuAction_ = nullptr;
  QPointer<QDialog> statusDialog_;
  QLabel *stateLabel_ = nullptr;
  QLabel *pidLabel_ = nullptr;
  QLabel *uptimeLabel_ = nullptr;
  QLabel *memoryLabel_ = nullptr;
  QLabel *cpuLabel_ = nullptr;
  QLabel *gpuLabel_ = nullptr;
  QPushButton *startButton_ = nullptr;
  QPushButton *stopButton_ = nullptr;
  QElapsedTimer uptime_;
  QElapsedTimer sampleClock_;
  quint64 lastCpuTime_ = 0;
  qint64 lastSampleMs_ = 0;
#ifdef _WIN32
  void *gpuQuery_ = nullptr;
  void *gpuCounter_ = nullptr;
#endif
};
