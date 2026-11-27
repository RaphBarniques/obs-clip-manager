#pragma once

#include <obs-module.h>
#include <util/platform.h>
#include <util/util.hpp>

#include <QWidget>
#include <functional>
#include <string>

struct QCefCookieManager {
  virtual ~QCefCookieManager() {}
  virtual bool DeleteCookies(const std::string &url, const std::string &name) = 0;
  virtual bool SetStoragePath(const std::string &storagePath, bool persistSessionCookies = false) = 0;
  virtual bool FlushStore() = 0;
  using cookie_exists_cb = std::function<void(bool)>;
  virtual void CheckForCookie(const std::string &site, const std::string &cookie, cookie_exists_cb callback) = 0;
};

class QCefWidget : public QWidget {
  Q_OBJECT
protected:
  explicit QCefWidget(QWidget *parent) : QWidget(parent) {}
public:
  virtual void setURL(const std::string &url) = 0;
  virtual void setStartupScript(const std::string &script) = 0;
  virtual void allowAllPopups(bool allow) = 0;
  virtual void closeBrowser() = 0;
  virtual void reloadPage() = 0;
  virtual bool zoomPage(int direction) = 0;
  virtual void executeJavaScript(const std::string &script) = 0;
signals:
  void titleChanged(const QString &title);
  void urlChanged(const QString &url);
};

struct QCef {
  virtual ~QCef() {}
  virtual bool init_browser() = 0;
  virtual bool initialized() = 0;
  virtual bool wait_for_browser_init() = 0;
  virtual QCefWidget *create_widget(QWidget *parent, const std::string &url, QCefCookieManager *cookieManager = nullptr) = 0;
  virtual QCefCookieManager *create_cookie_manager(const std::string &storagePath, bool persistSessionCookies = false) = 0;
  virtual BPtr<char> get_cookie_path(const std::string &storagePath) = 0;
  virtual void add_popup_whitelist_url(const std::string &url, QObject *object) = 0;
  virtual void add_force_popup_url(const std::string &url, QObject *object) = 0;
};

inline void *obsBrowserLibrary()
{
  obs_module_t *module = obs_get_module("obs-browser");
  return module ? obs_get_module_lib(module) : nullptr;
}

inline QCef *obsBrowserCreatePanel()
{
  void *library = obsBrowserLibrary();
  if (!library)
    return nullptr;
  using CreateFunction = QCef *(*)();
  auto create = reinterpret_cast<CreateFunction>(os_dlsym(library, "obs_browser_create_qcef"));
  return create ? create() : nullptr;
}
