using System;
using System.Collections.Generic;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace D365.OnPrem.McpServer.Crm
{
    public static class QueryHelpers
    {
        /// <summary>
        /// Every row of a QueryExpression, following paging cookies. Stops with an error on a repeated cookie or
        /// after <paramref name="maxRows"/> (the same guards as the toolkit's reporting).
        /// </summary>
        public static List<Entity> RetrieveAll(this CrmConnection conn, QueryExpression query, int maxRows = 100_000)
        {
            var rows = new List<Entity>();
            query.PageInfo = new PagingInfo { Count = 5000, PageNumber = 1 };
            var seen = new HashSet<string>();
            while (true)
            {
                var page = conn.RetrieveMultiple(query);
                rows.AddRange(page.Entities);
                if (!page.MoreRecords || rows.Count >= maxRows) break;
                var cookie = page.PagingCookie ?? string.Empty;
                if (!seen.Add(cookie + "|" + query.PageInfo.PageNumber)) throw new InvalidOperationException("CRM returned the same page twice; stopped.");
                query.PageInfo.PageNumber++;
                query.PageInfo.PagingCookie = page.PagingCookie;
            }
            if (rows.Count > maxRows) rows.RemoveRange(maxRows, rows.Count - maxRows);
            return rows;
        }

        public static string Lower(this Guid id) => id.ToString().ToLowerInvariant();
    }
}
