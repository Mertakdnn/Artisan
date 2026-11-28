using ECommons;
using ECommons.DalamudServices;
using ECommons.Logging;
using System;
using System.Linq;
using System.Numerics;

namespace Artisan.IPC
{
    internal static class NavmeshIPC
    {
        public static bool IsEnabled =>
            Svc.PluginInterface.InstalledPlugins.Any(x => x.InternalName == "vnavmesh" && x.IsLoaded);

        public static bool IsReady()
        {
            if (!IsEnabled) return false;
            try
            {
                return Svc.PluginInterface.GetIpcSubscriber<bool>("vnavmesh.Nav.IsReady").InvokeFunc();
            }
            catch (Exception ex)
            {
                ex.LogDebug();
                return false;
            }
        }

        public static float GetBuildProgress()
        {
            if (!IsEnabled) return -1f;
            try
            {
                return Svc.PluginInterface.GetIpcSubscriber<float>("vnavmesh.Nav.BuildProgress").InvokeFunc();
            }
            catch (Exception ex)
            {
                ex.LogDebug();
                return -1f;
            }
        }

        public static bool PathfindInProgress()
        {
            if (!IsEnabled) return false;
            try
            {
                return Svc.PluginInterface.GetIpcSubscriber<bool>("vnavmesh.SimpleMove.PathfindInProgress").InvokeFunc()
                    || Svc.PluginInterface.GetIpcSubscriber<bool>("vnavmesh.Nav.PathfindInProgress").InvokeFunc();
            }
            catch (Exception ex)
            {
                ex.LogDebug();
                return false;
            }
        }

        public static bool IsRunning()
        {
            if (!IsEnabled) return false;
            try
            {
                return Svc.PluginInterface.GetIpcSubscriber<bool>("vnavmesh.Path.IsRunning").InvokeFunc();
            }
            catch (Exception ex)
            {
                ex.LogDebug();
                return false;
            }
        }

        public static void Stop()
        {
            if (!IsEnabled) return;
            try
            {
                Svc.PluginInterface.GetIpcSubscriber<object>("vnavmesh.Path.Stop").InvokeAction();
            }
            catch (Exception ex)
            {
                ex.LogDebug();
            }
        }

        public static bool MoveTo(Vector3 destination, bool fly = false)
        {
            if (!IsEnabled) return false;
            try
            {
                return Svc.PluginInterface.GetIpcSubscriber<Vector3, bool, bool>("vnavmesh.SimpleMove.PathfindAndMoveTo")
                    .InvokeFunc(destination, fly);
            }
            catch (Exception ex)
            {
                ex.LogDebug();
                return false;
            }
        }

        public static bool MoveCloseTo(Vector3 destination, bool fly = false, float range = 3.2f)
        {
            if (!IsEnabled) return false;
            try
            {
                return Svc.PluginInterface.GetIpcSubscriber<Vector3, bool, float, bool>("vnavmesh.SimpleMove.PathfindAndMoveCloseTo")
                    .InvokeFunc(destination, fly, range);
            }
            catch (Exception ex)
            {
                ex.LogDebug();
                return MoveTo(destination, fly);
            }
        }

        public static Vector3? NearestPoint(Vector3 pos, float halfExtentXZ = 5f, float halfExtentY = 5f)
        {
            if (!IsEnabled) return null;
            try
            {
                return Svc.PluginInterface.GetIpcSubscriber<Vector3, float, float, Vector3?>("vnavmesh.Query.Mesh.NearestPoint")
                    .InvokeFunc(pos, halfExtentXZ, halfExtentY);
            }
            catch (Exception ex)
            {
                ex.LogDebug();
                return null;
            }
        }

        public static Vector3? NearestPointReachable(Vector3 pos, float halfExtentXZ = 6f, float halfExtentY = 6f)
        {
            if (!IsEnabled) return null;
            try
            {
                return Svc.PluginInterface.GetIpcSubscriber<Vector3, float, float, Vector3?>("vnavmesh.Query.Mesh.NearestPointReachable")
                    .InvokeFunc(pos, halfExtentXZ, halfExtentY);
            }
            catch (Exception ex)
            {
                ex.LogDebug();
                return null;
            }
        }
    }
}
