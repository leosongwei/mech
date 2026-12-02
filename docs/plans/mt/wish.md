# 多线程重构

现在考虑重构引擎，实现多线程。

考虑一个典型的现有系统：

```csharp
# Systems/Flights/Ballistic.cs
namespace Mech.Server.Systems;

public static partial class Flights
{
    public static class Ballistic
    {
        public static void run(World world, float dt)
        {
            var e = world.ecs;
            foreach (var g in e.groups(RoundColumns.OnBullet)) // 遍历所有符合的archetype
            {
                var c = new RoundColumns(g);
                foreach (var r in c) // 遍历该archetype中所有实体
                {
                    if (!flying(r.hit_t)) continue;
                    var wd = Defs.WEAPONS[r.wid];
                    var p0 = r.pos;
                    var vel = r.vel;
                    var v = new Vec3(vel.x, vel.y - wd.g * dt, vel.z);
                    _move(world, r, p0, v, dt);
                }
            }
        }
    }
}
```

当然不是所有系统都这么板正。我希望分为几步：

1. 把能这样做的系统都正规化成这种形式。（我猜现在应该还有很多早期代码，直接字典访问实体组件的。
2. 对于不能这样做的，都挑出来看能否重构成这样（这一步我们需要讨论）
3. 重构

# 重构

暂时希望这样，到时候再讨论：

* 把两个遍历提到引擎层，在遍历所有实体的这个层面增加多线程功能。
* 一个system的类来声明它需要的组件集合，声明它是否线程安全
* 保留原始system机制，便于实现一些单例系统
* 暂时不做系统间依赖（还是线性顺序，网状顺序以后再做）