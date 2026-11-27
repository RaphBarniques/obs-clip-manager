#pragma once

#include <QObject>

class QLabel;
class QEvent;
class QStackedLayout;
class QWidget;
struct QCef;
class QCefWidget;

class DockController final : public QObject {
  Q_OBJECT
public:
  explicit DockController(QObject *parent = nullptr);
  ~DockController() override;
  bool install();

public slots:
  void setEngineRunning(bool running);

protected:
  bool eventFilter(QObject *watched, QEvent *event) override;

private:
  void createBrowser();
  void destroyBrowser();

  QWidget *container_ = nullptr;
  QLabel *status_ = nullptr;
  QStackedLayout *layout_ = nullptr;
  QCef *cef_ = nullptr;
  QCefWidget *browser_ = nullptr;
  bool browserCreationPending_ = false;
  bool engineRunning_ = false;
};
