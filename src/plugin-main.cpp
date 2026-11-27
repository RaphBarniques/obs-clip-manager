#include <obs-frontend-api.h>
#include <obs-module.h>
#include <plugin-support.h>

#include <memory>

#include "engine-controller.hpp"
#include "dock-controller.hpp"

OBS_DECLARE_MODULE()
OBS_MODULE_USE_DEFAULT_LOCALE(PLUGIN_NAME, "fr-FR")

static std::unique_ptr<EngineController> engine;
static std::unique_ptr<DockController> dock;

const char *obs_module_description(void)
{
  return obs_module_text("Plugin.Description");
}

bool obs_module_load(void)
{
  engine = std::make_unique<EngineController>();
  dock = std::make_unique<DockController>();
  dock->install();
  QObject::connect(engine.get(), &EngineController::runningChanged, dock.get(), &DockController::setEngineRunning);
  engine->installToolsMenu();
  engine->start();
  obs_log(LOG_INFO, "plugin loaded successfully (version %s)", PLUGIN_VERSION);
  return true;
}

void obs_module_unload(void)
{
  dock.reset();
  engine.reset();
  obs_log(LOG_INFO, "plugin unloaded");
}
