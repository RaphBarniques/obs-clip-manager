#include "dock-controller.hpp"
#include "browser-panel.hpp"

#include <obs-frontend-api.h>
#include <obs-module.h>

#include <QLabel>
#include <QEvent>
#include <QStackedLayout>
#include <QTimer>

namespace {
constexpr const char *DockId = "obs-clip-manager-dock";
constexpr const char *EngineUrl = "http://127.0.0.1:17394";
}

DockController::DockController(QObject *parent) : QObject(parent) {}

DockController::~DockController()
{
  destroyBrowser();
  obs_frontend_remove_dock(DockId);
}

bool DockController::install()
{
  container_ = new QWidget;
  container_->installEventFilter(this);
  layout_ = new QStackedLayout(container_);
  layout_->setContentsMargins(0, 0, 0, 0);
  status_ = new QLabel("Démarrage du moteur OBS Clip Manager…", container_);
  status_->setAlignment(Qt::AlignCenter);
  status_->setWordWrap(true);
  layout_->addWidget(status_);

  if (!obs_frontend_add_dock_by_id(DockId, "OBS Clip Manager", container_)) {
    blog(LOG_ERROR, "Unable to register OBS Clip Manager dock");
    delete container_;
    container_ = nullptr;
    return false;
  }
  return true;
}

bool DockController::eventFilter(QObject *watched, QEvent *event)
{
  if (watched == container_ && event->type() == QEvent::Hide) {
    browserCreationPending_ = false;
    destroyBrowser();
  } else if (watched == container_ && event->type() == QEvent::Show && engineRunning_) {
    status_->setText("Connexion au moteur OBS Clip Manager…");
    layout_->setCurrentWidget(status_);
    browserCreationPending_ = true;
    QTimer::singleShot(500, this, &DockController::createBrowser);
  }
  return QObject::eventFilter(watched, event);
}

void DockController::setEngineRunning(bool running)
{
  if (!container_)
    return;
  engineRunning_ = running;
  if (!running) {
    destroyBrowser();
    status_->setText("Le moteur OBS Clip Manager est arrêté.\nUtilisez le menu Outils pour le démarrer.");
    layout_->setCurrentWidget(status_);
    return;
  }
  if (!container_->isVisible())
    return;
  if (browser_) {
    QTimer::singleShot(1200, browser_, [this] { if (browser_) { browser_->reloadPage(); layout_->setCurrentWidget(browser_); } });
    return;
  }
  if (browserCreationPending_)
    return;
  browserCreationPending_ = true;
  status_->setText("Connexion au moteur OBS Clip Manager…");
  QTimer::singleShot(1200, this, &DockController::createBrowser);
}

void DockController::createBrowser()
{
  browserCreationPending_ = false;
  if (!engineRunning_ || !container_ || !container_->isVisible())
    return;
  if (browser_) {
    browser_->reloadPage();
    layout_->setCurrentWidget(browser_);
    return;
  }

  cef_ = obsBrowserCreatePanel();
  if (!cef_) {
    status_->setText("Le module obs-browser est requis pour afficher OBS Clip Manager.");
    blog(LOG_ERROR, "obs-browser panel API unavailable");
    return;
  }
  cef_->init_browser();
  browser_ = cef_->create_widget(container_, EngineUrl, nullptr);
  if (!browser_) {
    status_->setText("Impossible de créer le navigateur intégré.");
    return;
  }
  browser_->allowAllPopups(false);
  layout_->addWidget(browser_);
  layout_->setCurrentWidget(browser_);
}

void DockController::destroyBrowser()
{
  if (!browser_)
    return;

  QCefWidget *browser = browser_;
  browser_ = nullptr;
  if (layout_)
    layout_->removeWidget(browser);
  browser->closeBrowser();
  browser->deleteLater();
}
