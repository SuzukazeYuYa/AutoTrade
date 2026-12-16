using System;
using System.Collections.Generic;

namespace AutoTrade;

/// <summary>
/// 帧驱动协程：<c>yield return 秒数</c> 表示等待对应时长后再继续。
/// 所有游戏调用都在 Framework 线程，避免跨线程访问游戏内存。
/// </summary>
internal sealed class Coroutine(IEnumerator<float> routine)
{
    private float _wait;

    internal bool IsDone { get; private set; }

    internal void Tick(float delta)
    {
        if (IsDone) return;
        if (_wait > 0f)
        {
            _wait -= delta;
            return;
        }

        if (!routine.MoveNext())
        {
            IsDone = true;
            return;
        }

        _wait = MathF.Max(0f, routine.Current);
    }

    internal void Cancel()
    {
        routine.Dispose();
        IsDone = true;
    }
}