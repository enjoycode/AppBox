namespace AppBoxDesign.AI;

/// <summary>
/// service-model-ops技能包sql-query手册资源正文(经AgentSkillResource特性挂载于ServiceModelOpsSkill，模型经read_skill_resource按需读取)。
/// API面以 AppStudio/DummyCode/ServiceBaseDummyCode.cs(服务工程编译基线)为准——两者失步时以dummy code为准修订本文；
/// </summary>
internal static class SqlQueryReference
{
    public const string Text = """
                               # AppBox服务伪代码SQL查询手册

                               本手册是ServiceModel内编写查询与更新命令代码的唯一API参考。API面以服务工程编译基线(ServiceBaseDummyCode)为准，文中名称与其一一对应；实体类名以工作区实际模型为准(写前用find_model核对；实体类生成于 应用名.Entities 命名空间，服务中以Entities.Order形式引用，下文示例实体名均为占位)。

                               ## 1. 查询：SqlQuery<T>

                               构造：var q = new SqlQuery<Entities.Order>();(T必须为Sql实体)。

                               ### 1.1 过滤
                               - Where(t => 条件)：单表条件；AndWhere/OrWhere以同名追加条件(三者均有join条件重载)。
                               - 谓词函数：字段值扩展方法In(集合)/NotIn(集合)译为IN/NOT IN；字符串Contains(...)译为Like；常规比较与算术运算符可用。
                               - EntityRef导航属性成员链可直接用于过滤与投影，运行时自动生成Left Join：q.Where(t => t.City.Name == "无锡")。

                               ### 1.2 手工Join(实体未建EntityRef关系时用)
                               SqlTable<T>为join占位表；join类型有InnerJoin/LeftJoin/RightJoin/FullJoin：

                               ```
                               var q = new SqlQuery<Entities.Customer>();
                               var j = new SqlTable<Entities.City>();
                               q.LeftJoin(j, (cus, city) => cus.CityCode == city.Code);
                               q.Where(j, (cus, city) => city.Name == "无锡");
                               var list = await q.ToListAsync(j, (cus, city) => new { cus.Id, cus.Name, CityName = city.Name });
                               ```

                               ### 1.3 预加载Include/ThenInclude
                               ```
                               var q = new SqlQuery<Entities.Order>();
                               q.Include(order => order.Customer).ThenInclude(customer => customer.City);
                               var order = await q.ToSingleAsync();
                               ```
                               - EntitySet集合导航同样可Include：Include(o => o.Items).ThenInclude(i => i.Product)。
                               - 可选参数includeEntityRefFields默认false(ToSingleAsync/ToListAsync亦有同名参数)。
                               - 注意：加载EntitySet属性会单独生成Sql，不建议ToListAsync()时预加载EntitySet，更不建议嵌套预加载EntitySet；不支持Lazy loading与Explicit loading。

                               ### 1.4 排序、分页、计数
                               OrderBy(t => t.X)/OrderByDesc(t => t.X)、Skip(n)、Take(m)、CountAsync()。
                               分页范式：先CountAsync取总数，再Skip/Take + ToListAsync(见示例2)。

                               ### 1.5 分组与聚合
                               ```
                               q.GroupBy(t => t.ProductCode).Having(t => SqlFunc.Sum(t.Quantity) > 0);
                               var rows = await q.ToListAsync(t => new { t.ProductCode, Amount = SqlFunc.Sum(t.Quantity) });
                               ```
                               聚合函数：SqlFunc.Sum/SqlFunc.Avg(支持int/long字段)。

                               ### 1.6 子查询
                               ```
                               var s = new SqlQuery<Entities.Product>();
                               q.Where(t => t.ProductCode.In(s.Where(p => p.Name.Contains("15")).AsSubQuery(p => p.Code)));
                               ```
                               AsSubQuery(selector)把查询转为子查询：可作IN源，也可作为join表参与连接；子查询自身有ToDataTableAsync。

                               ### 1.7 终结器(只有这些才落库执行；未终结的查询不会执行)
                               - ToListAsync()：实体列表，可选includeEntityRefFields。
                               - ToListAsync(selector)：匿名类投影列表，如 t => new { t.Id, Name = t.Name }。
                               - ToListAsync(join, selector)：带join的投影。
                               - ToSingleAsync()：单个实体，可选includeEntityRefFields，可与Include联用。
                               - ToScalarAsync(selector)：标量。
                               - ToDataTableAsync(selector)：动态数据表；selector必须为返回匿名类的Lambda。
                               - ToTreeAsync(children, includeEntityRefFields)：树形结构；children为返回EntitySet<T>的Lambda。
                               - ToTreePathAsync(parent, textMember)：树节点路径；parent返回父实体，textMember返回节点文本。

                               ## 2. 写入与命令

                               ### 2.1 单实体
                               实体实例上的InsertAsync/UpdateAsync/DeleteAsync(扩展方法，均可选传事务参数)。

                               ### 2.2 批量/原子更新与删除命令
                               SqlUpdateCommand<T>：Where(条件) + Update(设置器) + Output(返回值选择器，可选) + ExecAsync(txn)。
                               SqlDeleteCommand<T>：Where(条件) + ExecAsync(txn)。
                               SqlUpdateCommand也适用于仅更新单个或少量字段：无需查出实体再调整个UpdateAsync，Update只设置要改的字段。
                               Update设置器可引用字段现值实现数据库原子加减(如原子扣减/累加库存量)：t.Amount = t.Amount - amount即一步完成读改写。
                               Output返回值选择器取得本次更新后的字段值，配合原子设置器可实现原子变更并即时校验(见示例4)。
                               Output铁律：必须在ExecAsync之前声明；UpdateOutputs结果(Count与索引器)只能在ExecAsync执行完毕后读取。

                               ### 2.3 事务
                               经实体扩展方法GetSqlStore()取存储，BeginTransactionAsync()开启事务；ExecAsync/InsertAsync等显式传事务参数；成功时txn.Commit()，异常直接抛出回滚。

                               ## 3. 完整示例

                               ### 示例1：In + 导航属性过滤
                               ```
                               var codes = new string[] { "001", "003" };
                               var q = new SqlQuery<Entities.OrderItem>();
                               q.Where(t => t.ProductCode.In(codes));
                               q.AndWhere(t => t.Product.Name.Contains("Pro"));
                               return await q.ToListAsync();
                               ```

                               ### 示例2：分页
                               ```
                               var q = new SqlQuery<Entities.OrderItem>();
                               q.Where(t => t.Quantity > 0);
                               q.OrderBy(t => t.ProductCode);
                               q.Skip(2).Take(2);
                               var totalRows = await q.CountAsync();
                               return await q.ToListAsync();
                               ```

                               ### 示例3：EntityRef过滤 + 投影
                               ```
                               var q = new SqlQuery<Entities.Customer>();
                               q.Where(t => t.City.Name == "无锡");
                               return await q.ToListAsync(t => new { t.Id, t.Name, CityName = t.City.Name });
                               ```

                               ### 示例4：更新同时返回值(扣减库存)
                               ```
                               public async Task Subtract(int itemId, int amount)
                               {
                                   var stock = await new SqlQuery<Entities.Stocks>()
                                       .Where(t => t.ItemId == itemId).ToSingleAsync();
                                   using var txn = await stock.GetSqlStore().BeginTransactionAsync();
                                   var upcmd = new SqlUpdateCommand<Entities.Stocks>();
                                   upcmd.Where(t => t.ItemId == itemId);
                                   upcmd.Update(t => t.Amount = t.Amount - amount);
                                   var outs = upcmd.Output(t => t.Amount); //在下句执行前指定返回值
                                   await upcmd.ExecAsync(txn); //显式指定事务执行
                                   if (outs.Count != 1 || outs[0] < 0) //在执行后检查返回结果
                                       throw new Exception("库存不足");
                                   txn.Commit(); //成功递交事务
                               }
                               ```

                               ## 4. 严格约束
                               - API名以本手册为准：手册未列出的类型、成员与名称一律不存在，不得臆造或从别处借名。
                               - Lambda由代码生成器解析翻译而非.NET执行：只使用本手册列出的成员访问、运算符与谓词/聚合函数，勿写任意LINQ或方法调用；存疑语法参考既有服务代码(read_doc)或ask_human。
                               - 不得臆造终结器或参数；手册未覆盖的能力(如原生SQL)一律ask_human转人工。
                               """;
}